using System.Collections.Concurrent;
using System.Text;

namespace Switchyard.Core.Git;

public enum ChangeKind { Added, Modified, Deleted, Renamed, Untracked, Conflicted }

public sealed record FileChange(string Path, string? OriginalPath, ChangeKind Kind, int Added, int Removed);

public sealed record RepoStatus(string? Branch, string? Head, string? Upstream, int Ahead, int Behind, string? DefaultBranch, bool HasRemote, IReadOnlyList<FileChange> Files);

public sealed record Branch(string Name, bool IsCurrent, bool IsRemote)
{
    public string Reference => (IsRemote ? "refs/remotes/" : "refs/heads/") + Name;
}

public sealed class GitException(string message) : Exception(message);

/// <summary>Uses the user's own git, so their credentials, hooks and signing setup all apply.</summary>
public sealed class GitService
{
    static readonly Dictionary<string, string> Quiet = new() { ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_OPTIONAL_LOCKS"] = "0", ["LC_ALL"] = "C" };
    readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    static async Task<ProcessResult> TryAsync(string path, IEnumerable<string> args, TimeSpan? timeout = null, string? input = null)
    {
        try { return await ProcessRunner.RunAsync("git", ["--literal-pathspecs", .. args], path, Quiet, timeout: timeout, input: input); }
        catch (Exception e) when (e is FileNotFoundException or TimeoutException or System.ComponentModel.Win32Exception or DirectoryNotFoundException) { throw new GitException(e.Message); }
    }

    static async Task<string> RunAsync(string path, IEnumerable<string> args, TimeSpan? timeout = null, string? input = null)
    {
        var result = await TryAsync(path, args, timeout, input);
        return result.Ok ? result.Output : throw new GitException(result.Message);
    }

    async Task<T> LockedAsync<T>(string path, Func<Task<T>> action)
    {
        var gate = _locks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { return await action(); }
        finally { gate.Release(); }
    }

    public async Task<bool> IsRepositoryAsync(string path) =>
        Directory.Exists(path) && (await TryAsync(path, ["rev-parse", "--is-inside-work-tree"])) is { Ok: true, Output: var o } && o.Trim() == "true";

    public Task InitializeAsync(string path) => RunAsync(path, ["init"]);

    public async Task<RepoStatus> GetStatusAsync(string path)
    {
        var raw = await RunAsync(path, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all"]);
        string? branch = null, head = null, upstream = null;
        int ahead = 0, behind = 0;
        var files = new List<FileChange>();
        var counts = await LineCountsAsync(path);
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');

        var parts = raw.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var line = parts[i];
            if (line.StartsWith("# branch.oid ", StringComparison.Ordinal)) head = line[13..] is "(initial)" ? null : line[13..];
            else if (line.StartsWith("# branch.head ", StringComparison.Ordinal)) branch = line[14..] is "(detached)" ? null : line[14..];
            else if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal)) upstream = line[18..];
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var ab = line[12..].Split(' ');
                ahead = int.Parse(ab[0][1..]);
                behind = int.Parse(ab[1][1..]);
            }
            else if (line.StartsWith("? ", StringComparison.Ordinal))
                files.Add(new FileChange(line[2..], null, ChangeKind.Untracked, CountLines(Path.Combine(root, line[2..])), 0));
            else if (line.Length > 2 && line[0] is '1' or '2' or 'u')
            {
                // Path is the last field: 1 has 8 fields before it, 2 has 9, u has 10.
                var fields = line.Split(' ', line[0] switch { '1' => 9, '2' => 10, _ => 11 });
                var file = fields[^1];
                var original = line[0] == '2' ? parts[++i] : null;
                var xy = fields[1];
                var kind = line[0] == 'u' ? ChangeKind.Conflicted : original is not null ? ChangeKind.Renamed
                    : xy.Contains('D') ? ChangeKind.Deleted : xy.Contains('A') ? ChangeKind.Added : ChangeKind.Modified;
                var (added, removed) = counts.GetValueOrDefault(file);
                files.Add(new FileChange(file, original, kind, added, removed));
            }
        }
        var remotes = (await RunAsync(path, ["remote"])).Trim();
        return new RepoStatus(branch, head, upstream, ahead, behind, await DefaultBranchAsync(path), remotes.Length > 0, files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList());
    }

    static async Task<Dictionary<string, (int, int)>> LineCountsAsync(string path)
    {
        var counts = new Dictionary<string, (int, int)>();
        var result = await TryAsync(path, ["diff", "HEAD", "--numstat", "-z"]);
        if (!result.Ok) return counts; // No commits yet.
        var parts = result.Output.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var fields = parts[i].Split('\t');
            if (fields.Length < 3) continue;
            var name = fields[2];
            if (name.Length == 0 && i + 2 < parts.Length) { name = parts[i + 2]; i += 2; } // A rename lists old and new names separately.
            counts[name] = (int.TryParse(fields[0], out var a) ? a : 0, int.TryParse(fields[1], out var r) ? r : 0);
        }
        return counts;
    }

    static int CountLines(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > 1_000_000 || info.LinkTarget is not null) return 0;
            var bytes = File.ReadAllBytes(file);
            if (bytes.Length == 0 || bytes.AsSpan(0, Math.Min(8000, bytes.Length)).Contains((byte)0)) return 0;
            return bytes.Count(b => b == '\n') + (bytes[^1] == '\n' ? 0 : 1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    static async Task<string?> DefaultBranchAsync(string path)
    {
        var remote = await TryAsync(path, ["symbolic-ref", "--short", "refs/remotes/origin/HEAD"]);
        if (remote.Ok) return remote.Output.Trim() is var name && name.StartsWith("origin/", StringComparison.Ordinal) ? name[7..] : name;
        foreach (var candidate in (string[])["main", "master"])
            if ((await TryAsync(path, ["rev-parse", "--verify", "--quiet", $"refs/heads/{candidate}"])).Ok) return candidate;
        return null;
    }

    public async Task<string> GetDiffAsync(string path, FileChange file)
    {
        // Status paths are relative to the top of the repository, which may be above the open folder.
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        ProcessResult result;
        if (file.Kind == ChangeKind.Untracked)
            result = await TryAsync(root, ["diff", "--no-ext-diff", "--no-index", "--", OperatingSystem.IsWindows() ? "NUL" : "/dev/null", file.Path]);
        else
        {
            var hasHead = (await TryAsync(root, ["rev-parse", "--verify", "--quiet", "HEAD"])).Ok;
            string[] paths = file.OriginalPath is null ? [file.Path] : [file.OriginalPath, file.Path];
            result = await TryAsync(root, ["diff", "--no-ext-diff", hasHead ? "HEAD" : "--cached", "-M", "--", .. paths]);
        }
        // --no-index exits with 1 when the files differ.
        if (!result.Ok && !(file.Kind == ChangeKind.Untracked && result.ExitCode == 1)) throw new GitException(result.Message);
        var hunk = result.Output.IndexOf("\n@@", StringComparison.Ordinal);
        return hunk >= 0 ? result.Output[(hunk + 1)..] : result.Output;
    }

    public async Task<IReadOnlyList<Branch>> GetBranchesAsync(string path)
    {
        var raw = await RunAsync(path, ["for-each-ref", "--sort=-committerdate", "--format=%(HEAD)%09%(refname)%09%(symref)", "refs/heads", "refs/remotes"]);
        return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\t')).Where(f => f[2].Length == 0)
            .Select(f => f[1].StartsWith("refs/heads/", StringComparison.Ordinal)
                ? new Branch(f[1][11..], f[0] == "*", false) : new Branch(f[1][13..], false, true)).ToList();
    }

    public async Task CheckoutAsync(string path, Branch branch)
    {
        if (!branch.IsRemote) { await RunAsync(path, ["switch", "--", branch.Name]); return; }
        var local = branch.Name[(branch.Name.IndexOf('/') + 1)..];
        var exists = (await TryAsync(path, ["rev-parse", "--verify", "--quiet", $"refs/heads/{local}"])).Ok;
        await RunAsync(path, exists ? ["switch", "--", local] : ["switch", "--track", "-c", local, $"refs/remotes/{branch.Name}"]);
    }

    public async Task CreateBranchAsync(string path, string name)
    {
        await RunAsync(path, ["check-ref-format", "--branch", name]);
        await RunAsync(path, ["switch", "-c", name]);
    }

    public Task CommitAsync(string path, IReadOnlyList<FileChange> files, string message) => LockedAsync(path, async () =>
    {
        if (files.Count == 0) throw new GitException("Select at least one file to commit.");
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        var paths = string.Join('\0', files.SelectMany(f => f.OriginalPath is null ? [f.Path] : new[] { f.OriginalPath, f.Path }));
        string[] fromInput = ["--pathspec-from-file=-", "--pathspec-file-nul"]; // Avoids command-line length limits.
        // Unlike `git add`, this accepts paths whose deletion or rename is already staged.
        await RunAsync(root, ["update-index", "--add", "--remove", "--replace", "-z", "--stdin"], input: paths + "\0");
        // Restricting the commit to these paths leaves anything else the user staged alone.
        return await RunAsync(root, ["commit", "-m", message, .. fromInput], TimeSpan.FromMinutes(5), paths);
    });

    public Task PushAsync(string path) => LockedAsync(path, async () =>
    {
        var status = await GetStatusAsync(path);
        if (status.Branch is not { } branch) throw new GitException("Check out a branch before pushing.");
        return await RunAsync(path, status.Upstream is null ? ["push", "-u", "origin", $"refs/heads/{branch}:refs/heads/{branch}"] : ["push"], TimeSpan.FromMinutes(5));
    });

    public Task PullAsync(string path) => LockedAsync(path, () => RunAsync(path, ["pull", "--ff-only"], TimeSpan.FromMinutes(5)));

    public Task FetchAsync(string path) => RunAsync(path, ["fetch", "--prune"], TimeSpan.FromMinutes(2));

    /// <summary>
    /// Creates a worktree on a new branch cut from the given ref, or from the current commit. Files that
    /// git ignores but .worktreeinclude names, such as .env, are copied along.
    /// </summary>
    public Task<string> CreateWorktreeAsync(string repository, string directory, string branch, string? start = null) => LockedAsync(repository, async () =>
    {
        if (!(await TryAsync(repository, ["rev-parse", "--verify", "--quiet", "HEAD"])).Ok)
            throw new GitException("A worktree needs at least one commit in the repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
        await RunAsync(repository, ["worktree", "add", "--no-track", "-b", branch, directory, start ?? "HEAD"], TimeSpan.FromMinutes(5));
        try { await CopyIncludedAsync(repository, directory); }
        catch (GitException)
        {
            // Nothing has worked in it yet, and leaving it would block the next try.
            await TryAsync(repository, ["worktree", "remove", "--force", directory]);
            await TryAsync(repository, ["branch", "-D", "--", branch]);
            throw;
        }
        return directory;
    });

    public Task<string> CreateDetachedWorktreeAsync(string repository, string directory) => LockedAsync(repository, async () =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
        await RunAsync(repository, ["worktree", "add", "--detach", directory, "HEAD"], TimeSpan.FromMinutes(5));
        return directory;
    });

    static async Task CopyIncludedAsync(string repository, string directory)
    {
        var root = (await RunAsync(repository, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        var list = Path.Combine(root, ".worktreeinclude");
        if (!File.Exists(list)) return;
        async Task<string[]> Ignored(string rule) => (await RunAsync(root, ["ls-files", "-z", "--others", "--ignored", rule])).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var wanted = (await Ignored($"--exclude-from={list}")).ToHashSet();
        foreach (var file in (await Ignored("--exclude-standard")).Where(wanted.Contains))
        {
            var (from, to) = (new FileInfo(Path.Combine(root, file)), Path.Combine(directory, file));
            if (from.LinkTarget is not null || File.Exists(to)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                from.CopyTo(to);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new GitException($"Could not copy {file} into the worktree: {e.Message}"); }
        }
    }

    /// <summary>
    /// Refuses when that would lose work: git itself checks for uncommitted files, and commits that no
    /// branch or tag holds are checked here. The branch goes too, but only once it is fully merged.
    /// </summary>
    public Task RemoveWorktreeAsync(string repository, string directory) => LockedAsync(repository, async () =>
    {
        string? branch = null;
        if (Directory.Exists(directory))
        {
            branch = (await TryAsync(directory, ["symbolic-ref", "--quiet", "--short", "HEAD"])) is { Ok: true } head ? head.Output.Trim() : null;
            if (branch is null && (await RunAsync(directory, ["for-each-ref", "--count=1", "--contains", "HEAD"])).Trim().Length == 0)
                throw new GitException("The worktree has commits that are on no branch.");
        }
        await RunAsync(repository, ["worktree", "remove", directory], TimeSpan.FromMinutes(2));
        if (branch?.StartsWith("switchyard/", StringComparison.Ordinal) == true) await TryAsync(repository, ["branch", "-d", "--", branch]);
        return directory;
    });

    /// <summary>Subjects of the commits on this branch that the base branch does not have.</summary>
    public async Task<IReadOnlyList<string>> GetBranchCommitsAsync(string path, string baseBranch)
    {
        foreach (var reference in (string[])[$"refs/remotes/origin/{baseBranch}", $"refs/heads/{baseBranch}"])
            if (await TryAsync(path, ["log", "--format=%s", "--reverse", "-n", "50", $"{reference}..HEAD"]) is { Ok: true } log)
                return log.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return [];
    }

    public static string Slug(string text)
    {
        var slug = new StringBuilder();
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
            if (slug.Length >= 36) break;
        }
        return slug.ToString().Trim('-') is { Length: > 0 } s ? s : "thread";
    }
}
