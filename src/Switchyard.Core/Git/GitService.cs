using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Git;

public enum ChangeKind { Added, Modified, Deleted, Renamed, Untracked, Conflicted }

public sealed record FileChange(string Path, string? OriginalPath, ChangeKind Kind, int Added, int Removed);

public sealed record RepoStatus(string? Branch, string? Head, string? Upstream, int Ahead, int Behind, string? DefaultBranch, bool HasRemote, IReadOnlyList<FileChange> Files, string? Remote = null, bool MayHaveStashes = true)
{
    public bool Diverged => Ahead > 0 && Behind > 0;
}

public sealed record Commit(string Id, string Author, DateTimeOffset At, string Subject);

public sealed record Stash(string Id, string Name, string Text);

public sealed record Branch(string Name, bool IsCurrent, bool IsRemote)
{
    /// <summary>What it is called on this computer once it is checked out.</summary>
    public string LocalName => IsRemote ? Name[(Name.IndexOf('/') + 1)..] : Name;
    public string Reference => (IsRemote ? "refs/remotes/" : "refs/heads/") + Name;
}

/// <summary>A folder that a repository is checked out in. The main one is the repository's own.</summary>
public sealed record Worktree(string Path, string? Branch, string? Head, bool IsMain, bool IsLocked)
{
    public bool IsMissing => !Directory.Exists(Path);

    /// <summary>Some of the folder is left, but git cannot work in it, or would answer for a repository around it.</summary>
    public bool IsBroken => !IsMissing && !IsMain && !System.IO.Path.Exists(System.IO.Path.Combine(Path, ".git"));
}

public sealed class GitException(string message) : Exception(message);

/// <summary>Uses the user's own git, so their credentials, hooks and signing setup all apply.</summary>
public sealed class GitService
{
    static readonly Dictionary<string, string> Quiet = new() { ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_OPTIONAL_LOCKS"] = "0", ["LC_ALL"] = "C" };
    readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    /// <summary>File names are never patterns. Stash takes no names here, and with this flag it silently skips new files; check-ignore refuses the flag.</summary>
    static string[] Literal(IEnumerable<string> args) => args.First() is "stash" or "check-ignore" ? [] : ["--literal-pathspecs"];

    static async Task<ProcessResult> TryAsync(string path, IEnumerable<string> args, TimeSpan? timeout = null, string? input = null, string? index = null, int? outputLimit = null)
    {
        var env = index is null ? Quiet : new(Quiet) { ["GIT_INDEX_FILE"] = index };
        try { return await ProcessRunner.RunAsync("git", [.. Literal(args), .. args], path, env, timeout: timeout, input: input, outputLimit: outputLimit); }
        catch (Exception e) when (e is FileNotFoundException or TimeoutException or System.ComponentModel.Win32Exception or DirectoryNotFoundException) { throw new GitException(e.Message); }
    }

    static async Task<string> RunAsync(string path, IEnumerable<string> args, TimeSpan? timeout = null, string? input = null, string? index = null)
    {
        var result = await TryAsync(path, args, timeout, input, index);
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

    /// <summary>A quick look for a .git entry here or above, without starting git.</summary>
    public static bool LooksLikeRepository(string path)
    {
        for (var folder = new DirectoryInfo(path); folder is not null && !ShellEnvironment.IsCeiling(folder.FullName); folder = folder.Parent)
            if (Path.Exists(Path.Combine(folder.FullName, ".git"))) return true;
        return false;
    }

    const int MostFiles = 50_000;

    /// <summary>The files of a folder that git knows or would add, relative to it. Null when git cannot tell.</summary>
    public async Task<IReadOnlyList<string>?> ListFilesAsync(string path) =>
        await TryAsync(path, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"]) is { Ok: true } result ? [.. result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct().Take(MostFiles)] : null;

    /// <summary>The files of a folder, relative to it, without the ignored ones.</summary>
    public async Task<IReadOnlyList<string>> GetFilesAsync(string path)
    {
        if (await ListFilesAsync(path) is { } files) return files;
        return await Task.Run<IReadOnlyList<string>>(() => // Not a repository.
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 8, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint };
            return [.. Directory.EnumerateFiles(path, "*", options).Take(MostFiles).Select(f => Path.GetRelativePath(path, f).Replace('\\', '/')).Where(f => !f.Contains("node_modules/"))];
        });
    }

    public async Task<string> GetRootAsync(string path) => (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');

    /// <summary>The branch and the commit that are checked out; null for what there is none of.</summary>
    public async Task<(string? Branch, string? Commit)> GetHeadAsync(string path)
    {
        var branch = await TryAsync(path, ["symbolic-ref", "--short", "--quiet", "HEAD"]);
        var commit = await TryAsync(path, ["rev-parse", "--verify", "--quiet", "HEAD"]);
        return (branch.Ok ? branch.Output.Trim() : null, commit.Ok ? commit.Output.Trim() : null);
    }

    /// <summary>The default branch, and whether that is certain. It is a guess when git was never told which one the remote uses.</summary>
    public async Task<(string? Name, bool Certain)> GetDefaultBranchAsync(string path, string branch)
    {
        var remote = await RemoteAsync(path, branch);
        var recorded = await RecordedDefaultAsync(path, remote);
        return (recorded ?? await DefaultBranchAsync(path, null), recorded is not null || remote is null);
    }

    public Task InitializeAsync(string path) => RunAsync(path, ["init"]);

    /// <summary>The status, or null when the folder is not in a repository.</summary>
    public async Task<RepoStatus?> FindStatusAsync(string path)
    {
        // Status fails outside a repository, so asking first is only cheaper where it probably would.
        if (!Directory.Exists(path) || (!LooksLikeRepository(path) && !await IsRepositoryAsync(path))) return null;
        try { return await GetStatusAsync(path); }
        catch (GitException)
        {
            if (await IsRepositoryAsync(path)) throw;
            return null;
        }
    }

    bool? _countsStashes;

    /// <summary>Whether this git's status counts stashes in the format used here. Before 2.35 it takes the flag and says nothing.</summary>
    async Task<bool> CountsStashesAsync(string path) =>
        _countsStashes ??= Regex.Match(await RunAsync(path, ["version"]), @"\d+\.\d+") is { Success: true } found && Version.Parse(found.Value) >= new Version(2, 35);

    public async Task<RepoStatus> GetStatusAsync(string path)
    {
        var raw = await RunAsync(path, ["status", "--porcelain=v2", "--branch", "--show-stash", "-z", "--untracked-files=all"]);
        string? branch = null, head = null, upstream = null;
        int ahead = 0, behind = 0;
        var stashes = false;
        var files = new List<FileChange>();
        var parts = raw.Split('\0');
        // Each is only asked for when there is a file that needs it. A path that starts like this only costs an extra call.
        var counting = parts.Any(p => p.Length > 2 && p[0] is '1' or '2' or 'u') ? LineCountsAsync(path) : Task.FromResult(new Dictionary<string, (int, int)>());
        var finding = parts.Any(p => p.StartsWith("? ", StringComparison.Ordinal)) ? GetRootAsync(path) : Task.FromResult("");
        await Task.WhenAll(counting, finding);
        var (counts, root) = (await counting, await finding);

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
            else if (line.StartsWith("# stash ", StringComparison.Ordinal)) stashes = true;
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
        var remote = await RemoteAsync(path, branch);
        return new RepoStatus(branch, head, upstream, ahead, behind, await DefaultBranchAsync(path, remote, head is null ? null : branch), remote is not null, files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList(), remote,
            stashes || !await CountsStashesAsync(path));
    }

    /// <summary>Where the branch is pushed, following git's own settings before falling back to "origin".</summary>
    static async Task<string?> RemoteAsync(string path, string? branch)
    {
        var remotes = Lines(await RunAsync(path, ["remote"]));
        if (remotes.Length < 2) return remotes.FirstOrDefault();
        string[] settings = branch is null ? ["remote.pushDefault"] : [$"branch.{branch}.pushRemote", "remote.pushDefault", $"branch.{branch}.remote"];
        foreach (var setting in settings)
            if (await TryAsync(path, ["config", "--get", setting]) is { Ok: true } found && remotes.Contains(found.Output.Trim())) return found.Output.Trim();
        return remotes.Contains("origin") ? "origin" : remotes[0];
    }

    static string[] Lines(string output) => output.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

    static async Task<Dictionary<string, (int, int)>> LineCountsAsync(string path, params string[] range)
    {
        var counts = new Dictionary<string, (int, int)>();
        var result = await TryAsync(path, ["diff", "--numstat", "-M", "-z", .. range.Length > 0 ? range : ["HEAD"]]);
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

    static async Task<string?> RecordedDefaultAsync(string path, string? remote) =>
        remote is not null && await TryAsync(path, ["symbolic-ref", $"refs/remotes/{remote}/HEAD"]) is { Ok: true } head ? head.Output.Trim()[$"refs/remotes/{remote}/".Length..] : null;

    /// <summary>A branch that is known to exist saves looking for it.</summary>
    static async Task<string?> DefaultBranchAsync(string path, string? remote, string? existing = null)
    {
        if (await RecordedDefaultAsync(path, remote) is { } recorded) return recorded;
        if (existing == "main") return existing;
        var found = Lines(await RunAsync(path, ["for-each-ref", "--format=%(refname)", "refs/heads/main", "refs/heads/master"])); // Also lists main/x.
        return ((string[])["main", "master"]).FirstOrDefault(b => found.Contains($"refs/heads/{b}"));
    }

    public async Task<string> GetDiffAsync(string path, FileChange file) => Hunks(await GetPatchAsync(path, file));

    /// <summary>At least this many characters of a diff, if it has them, without reading all of a huge one.</summary>
    public async Task<string> GetDiffStartAsync(string path, FileChange file, int length) => Hunks(await GetPatchAsync(path, file, length + 20_000)); // The rest is for the lines above the first hunk.

    /// <summary>The branch, and a text that differs once that, the last commit or one of the files on disk has changed.</summary>
    public async Task<(string? Branch, string State)> GetStampAsync(string path, IReadOnlyList<FileChange> files)
    {
        var root = await GetRootAsync(path);
        var branch = await TryAsync(root, ["symbolic-ref", "--quiet", "--short", "HEAD"]) is { Ok: true } found ? found.Output.Trim() : null;
        var state = new StringBuilder($"{branch}\n{(await TryAsync(root, ["rev-parse", "--verify", "--quiet", "HEAD"])).Output}");
        foreach (var file in files)
        {
            var info = new FileInfo(Path.Combine(root, file.Path));
            state.Append($"{file.Kind} {file.OriginalPath} {file.Path} ");
            if (Directory.Exists(info.FullName) && info.LinkTarget is null) state.Append((await TryAsync(info.FullName, ["rev-parse", "HEAD"])).Output); // A submodule.
            else if (info.Exists || info.LinkTarget is not null) state.Append($"{(info.LinkTarget is null ? info.Length : 0)} {info.LastWriteTimeUtc.Ticks} {info.LinkTarget} {(OperatingSystem.IsWindows() ? null : info.UnixFileMode)}");
            state.Append('\n');
        }
        return (branch, state.ToString());
    }

    /// <summary>The user's own settings for diffs must not change the format, because parts of it are applied again.</summary>
    static readonly string[] PlainDiff = ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--unified=3", "--src-prefix=a/", "--dst-prefix=b/"];

    static async Task<string> GetPatchAsync(string path, FileChange file, int? limit = null)
    {
        // Status paths are relative to the top of the repository, which may be above the open folder.
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        ProcessResult result;
        if (file.Kind == ChangeKind.Untracked)
            result = await TryAsync(root, [.. PlainDiff, "--no-index", "--", OperatingSystem.IsWindows() ? "NUL" : "/dev/null", file.Path], outputLimit: limit);
        else
        {
            var hasHead = (await TryAsync(root, ["rev-parse", "--verify", "--quiet", "HEAD"])).Ok;
            string[] paths = file.OriginalPath is null ? [file.Path] : [file.OriginalPath, file.Path];
            result = await TryAsync(root, [.. PlainDiff, hasHead ? "HEAD" : "--cached", "-M", "--", .. paths], outputLimit: limit);
        }
        // --no-index exits with 1 when the files differ.
        if (!result.Ok && !(file.Kind == ChangeKind.Untracked && result.ExitCode == 1)) throw new GitException(result.Message);
        return result.Output;
    }

    static string Hunks(string diff) => diff.IndexOf("\n@@", StringComparison.Ordinal) is >= 0 and var hunk ? diff[(hunk + 1)..] : diff;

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
        var local = branch.LocalName;
        var exists = (await TryAsync(path, ["rev-parse", "--verify", "--quiet", $"refs/heads/{local}"])).Ok;
        await RunAsync(path, exists ? ["switch", "--", local] : ["switch", "--track", "-c", local, $"refs/remotes/{branch.Name}"]);
    }

    /// <summary>The other folder that has this branch checked out, for which git refuses to check it out here. Null when there is none, or it is gone.</summary>
    public async Task<string?> FindWorktreeAsync(string path, Branch branch)
    {
        string? folder = null;
        List<string> found = [];
        foreach (var line in Lines(await RunAsync(path, ["worktree", "list", "--porcelain"])))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal)) folder = line[9..];
            else if (folder is not null && line == $"branch refs/heads/{branch.LocalName}"
                && Path.Exists(Path.Combine(folder, ".git")) // Or git would answer for a repository around what is left of a worktree.
                && await IsRepositoryAsync(folder)) found.Add(await GetRootAsync(folder));
        }
        return found.Count == 0 || found.Contains(await GetRootAsync(path)) ? null : found[0];
    }

    /// <summary>A name such as fix/flicker, with a number after it when a branch here or on a remote already has it. It becomes fix-flicker when there is a branch fix, because git cannot have both.</summary>
    public async Task<string> GetFreeBranchNameAsync(string path, string name)
    {
        const StringComparison any = StringComparison.OrdinalIgnoreCase; // Some file systems do not tell case apart.
        var branches = await GetBranchesAsync(path);
        if (branches.Any(b => !b.IsRemote && name.StartsWith(b.Name + "/", any))) name = name.Replace('/', '-');
        var free = name;
        for (var i = 2; branches.Any(b => b.LocalName.Equals(free, any) || b.LocalName.StartsWith(free + "/", any)); i++) free = $"{name}-{i}";
        return free;
    }

    /// <summary>Switches to a new branch from the current commit. Uncommitted changes come along.</summary>
    public async Task CreateBranchAsync(string path, string name)
    {
        await RunAsync(path, ["check-ref-format", "--branch", name]);
        await RunAsync(path, ["switch", "-c", name]);
    }

    /// <summary>With amend, the files join the last commit, and an empty message keeps the one it has.</summary>
    public Task CommitAsync(string path, IReadOnlyList<FileChange> files, string message, bool amend = false) => LockedAsync(path, async () =>
    {
        if (amend) await RequireOwnCommitAsync(path);
        if (files.Count == 0 && amend && message.Length > 0) return await RunAsync(path, ["commit", "--amend", "--only", "-m", message], TimeSpan.FromMinutes(5));
        if (files.Count == 0) throw new GitException("Select at least one file to commit.");
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        var paths = string.Join('\0', files.SelectMany(f => f.OriginalPath is null ? [f.Path] : new[] { f.OriginalPath, f.Path }));
        string[] fromInput = ["--pathspec-from-file=-", "--pathspec-file-nul"]; // Avoids command-line length limits.
        // Unlike `git add`, this accepts paths whose deletion or rename is already staged.
        await RunAsync(root, ["update-index", "--add", "--remove", "--replace", "-z", "--stdin"], input: paths + "\0");
        // Restricting the commit to these paths leaves anything else the user staged alone.
        return await RunAsync(root, ["commit", .. (string[])(amend ? ["--amend"] : []), .. (string[])(amend && message.Length == 0 ? ["--no-edit"] : ["-m", message]), .. fromInput], TimeSpan.FromMinutes(5), paths);
    });

    /// <summary>Commits some files whole and only chosen lines of others. What stays behind is still there, uncommitted.</summary>
    public Task CommitPartsAsync(string path, IReadOnlyList<FileChange> files, IReadOnlyList<(FileChange File, DiffPart Part)> parts, string message, bool amend = false) => LockedAsync(path, async () =>
    {
        if (amend) await RequireOwnCommitAsync(path);
        var root = await GetRootAsync(path);
        // Everything outside the choice comes from the last commit, which would throw away the other side of a merge.
        if ((await TryAsync(root, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"])).Ok) throw new GitException("A merge is in progress, so commit whole files.");
        var hasHead = (await TryAsync(root, ["rev-parse", "--verify", "--quiet", "HEAD"])).Ok;
        static string Paths(IEnumerable<FileChange> files) => string.Concat(files.SelectMany(f => f.OriginalPath is null ? [f.Path] : new[] { f.OriginalPath, f.Path }).Select(p => p + "\0"));
        var output = await WithIndexCopyAsync(root, async index =>
        {
            await RunAsync(root, hasHead ? ["read-tree", "--reset", "HEAD"] : ["read-tree", "--empty"], index: index);
            if (files.Count > 0) await RunAsync(root, ["update-index", "--add", "--remove", "--replace", "-z", "--stdin"], input: Paths(files), index: index);
            foreach (var (file, part) in parts)
            {
                var patch = await GetPatchAsync(root, file);
                if (Hunks(patch) != part.Diff) throw new GitException($"{file.Path} has changed since you chose lines in it. Look at it again first.");
                if (patch.Contains('\uFFFD')) throw new GitException($"{file.Path} is not UTF-8 text, so it can only be committed whole.");
                var head = patch.IndexOf("\n@@", StringComparison.Ordinal);
                if (head < 0 || file.Kind is ChangeKind.Deleted or ChangeKind.Conflicted) throw new GitException($"{file.Path} can only be committed whole.");
                await RunAsync(root, ["apply", "--cached", "--whitespace=nowarn", "-"], input: patch[..(head + 1)] + part.ToHunks(), index: index);
            }
            return await RunAsync(root, ["commit", .. (string[])(amend ? ["--amend"] : []), .. (string[])(amend && message.Length == 0 ? ["--no-edit"] : ["-m", message])], TimeSpan.FromMinutes(5), index: index);
        });
        // The user's own index still has the earlier versions, which would look like staged changes back to them.
        await RunAsync(root, ["reset", "--quiet", "--pathspec-from-file=-", "--pathspec-file-nul"], input: Paths([.. files, .. parts.Select(p => p.File)]));
        return output;
    });

    public Task PushAsync(string path) => LockedAsync(path, async () =>
    {
        var status = await GetStatusAsync(path);
        if (status.Branch is not { } branch) throw new GitException("Check out a branch before pushing.");
        return await RunAsync(path, status.Upstream is null ? ["push", "-u", status.Remote ?? "origin", $"refs/heads/{branch}:refs/heads/{branch}"] : ["push"], TimeSpan.FromMinutes(5));
    });

    /// <summary>Rewriting a commit that another branch or a remote also has would split their histories.</summary>
    static async Task RequireOwnCommitAsync(string path)
    {
        var current = (await TryAsync(path, ["symbolic-ref", "--quiet", "HEAD"])).Output.Trim();
        var holders = Lines(await RunAsync(path, ["for-each-ref", "--contains", "HEAD", "--format=%(refname)", "refs/heads", "refs/remotes", "refs/tags"]));
        if (holders.FirstOrDefault(h => h != current) is { } other)
            throw new GitException($"The last commit is also on {string.Join('/', other.Split('/').Skip(2))}, so it cannot be amended here. Make a new commit instead.");
    }

    public Task PullAsync(string path) => LockedAsync(path, () => RunAsync(path, ["pull", "--ff-only"], TimeSpan.FromMinutes(5)));

    /// <summary>Joins a branch with an upstream that moved on too. On a conflict everything goes back to how it was.</summary>
    public Task PullDivergedAsync(string path, bool rebase) => LockedAsync(path, async () =>
    {
        // Undoing is only safe from a clean start, and never for a merge that the user had already begun.
        if ((await RunAsync(path, ["status", "--porcelain", "--untracked-files=no"])).Length > 0) throw new GitException("Commit or stash your changes first.");
        foreach (var state in (string[])["MERGE_HEAD", "REBASE_HEAD", "CHERRY_PICK_HEAD"])
            if ((await TryAsync(path, ["rev-parse", "--verify", "--quiet", state])).Ok) throw new GitException("Another merge or rebase is already in progress in this folder.");
        await RunAsync(path, ["fetch"], TimeSpan.FromMinutes(5));
        string command = rebase ? "rebase" : "merge";
        var result = await TryAsync(path, rebase ? ["rebase", "@{upstream}"] : ["merge", "--no-edit", "@{upstream}"], TimeSpan.FromMinutes(5));
        if (result.Ok) return result.Output;
        var conflicts = Lines(await RunAsync(path, ["diff", "--name-only", "--diff-filter=U"]));
        await TryAsync(path, [command, "--abort"]);
        throw new GitException(conflicts.Length == 0 ? result.Message : $"Both sides changed {string.Join(", ", conflicts)}, so nothing was pulled. You can ask the agent to {command} the upstream branch and resolve the conflicts.");
    });

    /// <summary>Puts a file back to the last commit, or deletes it if it is new. This cannot be undone.</summary>
    public Task DiscardAsync(string path, FileChange file) => LockedAsync(path, async () =>
    {
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        if (file.Kind != ChangeKind.Untracked)
        {
            string[] paths = file.OriginalPath is null ? [file.Path] : [file.OriginalPath, file.Path];
            return await RunAsync(root, ["restore", "--source=HEAD", "--staged", "--worktree", "--", .. paths]);
        }
        try { File.Delete(Path.Combine(root, file.Path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new GitException(e.Message); }
        return "";
    });

    /// <summary>Works on a copy of the index, so what the user has staged is never touched.</summary>
    static async Task<T> WithIndexCopyAsync<T>(string root, Func<string, Task<T>> action)
    {
        var folder = Directory.CreateTempSubdirectory("switchyard-index-").FullName;
        try
        {
            var original = Path.GetFullPath((await RunAsync(root, ["rev-parse", "--git-path", "index"])).TrimEnd('\n', '\r'), root);
            var copy = Path.Combine(folder, "index");
            if (File.Exists(original)) File.Copy(original, copy); // It knows which files are unchanged, which makes this quick.
            return await action(copy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new GitException(e.Message); }
        finally { try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>
    /// Records every file that is not ignored, and returns the id of the tree. Leaves no trace in branches, history or the
    /// index; git removes the record by itself after some weeks. Null when the folder is not in a repository.
    /// </summary>
    public async Task<string?> SnapshotAsync(string path)
    {
        if (!await IsRepositoryAsync(path)) return null;
        var root = await GetRootAsync(path);
        return await WithIndexCopyAsync(root, async index =>
        {
            await RunAsync(root, ["add", "--all"], TimeSpan.FromSeconds(15), index: index);
            return (await RunAsync(root, ["write-tree"], index: index)).Trim();
        });
    }

    /// <summary>The files that differ between two snapshots, with whether each exists in the second.</summary>
    public async Task<IReadOnlyList<(string Path, bool Exists)>> CompareSnapshotsAsync(string path, string from, string to)
    {
        var fields = (await RunAsync(path, ["diff-tree", "-r", "-z", "--no-renames", "--ignore-submodules=all", "--name-status", from, to])).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return [.. fields.Chunk(2).Select(f => (f[1], f[0] != "D"))];
    }

    /// <summary>
    /// Takes the files that differ between two snapshots from the first state to the second. Does nothing at all when one
    /// of them is no longer as it was in the first.
    /// </summary>
    public Task RestoreSnapshotAsync(string path, string from, string to) => LockedAsync(path, async () =>
    {
        var root = await GetRootAsync(path);
        foreach (var tree in (string[])[from, to])
            if (!(await TryAsync(root, ["cat-file", "-e", tree])).Ok) throw new GitException("Git no longer has the earlier versions of these files.");
        var files = await CompareSnapshotsAsync(root, from, to);
        var now = await SnapshotAsync(root) ?? throw new GitException("The repository is gone.");
        var changed = (await CompareSnapshotsAsync(root, from, now)).Select(f => f.Path).ToHashSet();
        if (files.Select(f => f.Path).Where(changed.Contains).ToList() is { Count: > 0 } later)
            throw new GitException($"Nothing was changed, because these files were edited since then:\n{string.Join('\n', later.Take(10))}{(later.Count > 10 ? $"\nand {later.Count - 10} more" : "")}");

        return await WithIndexCopyAsync(root, async index =>
        {
            await RunAsync(root, ["read-tree", to], index: index);
            var known = (await RunAsync(root, ["ls-tree", "-r", "-z", "--name-only", from])).Split('\0').ToHashSet();
            // A file on disk that the first state left out was ignored then. It is not ours to overwrite.
            var write = files.Where(f => f.Exists && (known.Contains(f.Path) || !Path.Exists(Path.Combine(root, f.Path)))).Select(f => f.Path + '\0').ToList();
            if (write.Count > 0) await RunAsync(root, ["checkout-index", "--force", "-z", "--stdin"], input: string.Concat(write), index: index);

            var gone = files.Where(f => !f.Exists).Select(f => f.Path).ToList();
            if (gone.Count == 0) return "";
            // The same the other way: ignored in the second state means that it may well have existed.
            var ignored = await TryAsync(root, ["check-ignore", "--no-index", "-z", "--stdin"], input: string.Concat(gone.Select(g => $"./{g}\0")), index: index); // The dot keeps a leading colon from being special.
            if (ignored.ExitCode is not (0 or 1)) throw new GitException(ignored.Message);
            var kept = ignored.Output.Split('\0').ToHashSet();
            foreach (var file in gone.Where(g => !kept.Contains("./" + g)))
            {
                var full = Path.Combine(root, file);
                File.Delete(full);
                for (var parent = Path.GetDirectoryName(full); parent is not null && parent.Length > root.Length && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any(); parent = Path.GetDirectoryName(parent)) Directory.Delete(parent);
            }
            return "";
        });
    });

    public Task StashAsync(string path, string? message) => LockedAsync(path, () =>
        RunAsync(path, ["stash", "push", "--include-untracked", .. (string[])(string.IsNullOrWhiteSpace(message) ? [] : ["-m", message])], TimeSpan.FromMinutes(2)));

    /// <summary>Newest first. Every worktree of a repository shares one list.</summary>
    public async Task<IReadOnlyList<Stash>> GetStashesAsync(string path) =>
        Lines(await RunAsync(path, ["stash", "list", "--format=%H%x09%gd%x09%gs"])).Select(l => l.Split('\t', 3)).Select(f => new Stash(f[0], f[1], f[2])).ToList();

    public Task RestoreStashAsync(string path, Stash stash) => LockedAsync(path, async () =>
    {
        // Names are positions, which shift when another thread adds or takes a stash.
        if ((await GetStashesAsync(path)).FirstOrDefault(s => s.Id == stash.Id) is not { } current) throw new GitException("That stash is gone.");
        var result = await TryAsync(path, ["stash", "pop", "--index", current.Name], TimeSpan.FromMinutes(2));
        if (!result.Ok) result = await TryAsync(path, ["stash", "pop", current.Name], TimeSpan.FromMinutes(2)); // What was staged may no longer fit.
        return result.Ok ? result.Output : throw new GitException($"{result.Message}\nThe stash was kept.");
    });

    public Task DropStashAsync(string path, Stash stash) => LockedAsync(path, async () =>
    {
        if ((await GetStashesAsync(path)).FirstOrDefault(s => s.Id == stash.Id) is not { } current) throw new GitException("That stash is gone.");
        return await RunAsync(path, ["stash", "drop", current.Name]);
    });

    /// <summary>Whether what is checked out has this commit. Not when git does not know the commit.</summary>
    public async Task<bool> HasCommitAsync(string path, string commit) => (await TryAsync(path, ["merge-base", "--is-ancestor", commit, "HEAD"])).Ok;

    /// <summary>
    /// Whether the settings of a branch say that it came from a fork, as `gh pr checkout` leaves them: it follows a pull
    /// request, or an address instead of a remote.
    /// </summary>
    public async Task<bool> IsFromForkAsync(string path, string branch)
    {
        async Task<string> Get(string name) => await TryAsync(path, ["config", "--get", $"branch.{branch}.{name}"]) is { Ok: true } found ? found.Output.Trim() : "";
        return (await Get("merge")).StartsWith("refs/pull/", StringComparison.Ordinal) || (await Get("remote")).Contains(':');
    }

    /// <summary>Whether another branch or a tag also holds everything on this branch.</summary>
    public async Task<bool> IsHeldElsewhereAsync(string path, Branch branch) =>
        Lines(await RunAsync(path, ["for-each-ref", "--format=%(refname)", "--contains", branch.Reference])).Any(r => r != branch.Reference);

    /// <summary>Also when that loses commits, so ask first. Git refuses while a worktree is on the branch.</summary>
    public Task DeleteBranchAsync(string path, Branch branch) => branch.IsRemote ? throw new GitException("Only branches on this computer can be deleted here.")
        : LockedAsync(path, () => RunAsync(path, ["branch", "-D", "--", branch.Name]));

    public async Task<IReadOnlyList<Commit>> GetHistoryAsync(string path, int count = 50) =>
        await TryAsync(path, ["log", "-n", $"{count}", "--format=%H%x09%an%x09%cI%x09%s"]) is { Ok: true } log
            ? Lines(log.Output).Select(l => l.Split('\t', 4)).Where(f => f.Length == 4).Select(f => new Commit(f[0], f[1], DateTimeOffset.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture), f[3])).ToList() : [];

    public async Task<string> GetLastMessageAsync(string path) => (await RunAsync(path, ["log", "-1", "--format=%B"])).Trim();

    /// <summary>The commit where this branch left the base branch; null when they share none or are the same.</summary>
    public async Task<string?> GetBranchStartAsync(string path, string baseBranch, string? remote)
    {
        foreach (var reference in (string[])[$"refs/remotes/{remote}/{baseBranch}", $"refs/heads/{baseBranch}"])
            if (await TryAsync(path, ["merge-base", reference, "HEAD"]) is { Ok: true } found) return found.Output.Trim();
        return null;
    }

    /// <summary>The commit that worktrees of the same repository have in common, which is where they began.</summary>
    public async Task<string> GetCommonStartAsync(IReadOnlyList<string> worktrees)
    {
        var heads = await Task.WhenAll(worktrees.Select(async w => (await RunAsync(w, ["rev-parse", "HEAD"])).Trim()));
        return await TryAsync(worktrees[0], ["merge-base", "--octopus", .. heads]) is { Ok: true } found ? found.Output.Trim() : throw new GitException("The agents' branches have no history in common.");
    }

    /// <summary>What a commit is compared with: its first parent, or an empty tree for the first commit.</summary>
    public async Task<string> GetParentAsync(string path, string commit) =>
        await TryAsync(path, ["rev-parse", "--verify", "--quiet", $"{commit}^"]) is { Ok: true } parent ? parent.Output.Trim() : (await RunAsync(path, ["hash-object", "-t", "tree", "--stdin"], input: "")).Trim();

    public async Task<IReadOnlyList<FileChange>> GetChangesAsync(string path, string from, string to)
    {
        var counts = await LineCountsAsync(path, from, to);
        var parts = (await RunAsync(path, ["diff", "--name-status", "-M", "-z", from, to])).Split('\0');
        var files = new List<FileChange>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            var original = parts[i][0] is 'R' or 'C' ? parts[++i] : null;
            var kind = original is not null ? ChangeKind.Renamed : parts[i][0] switch { 'A' => ChangeKind.Added, 'D' => ChangeKind.Deleted, _ => ChangeKind.Modified };
            var (added, removed) = counts.GetValueOrDefault(parts[i + 1]);
            files.Add(new FileChange(parts[i + 1], original, kind, added, removed));
        }
        return files;
    }

    public async Task<string> GetDiffAsync(string path, FileChange file, string from, string to)
    {
        var root = (await RunAsync(path, ["rev-parse", "--show-toplevel"])).TrimEnd('\n', '\r');
        string[] paths = file.OriginalPath is null ? [file.Path] : [file.OriginalPath, file.Path];
        return Hunks(await RunAsync(root, ["diff", "--no-ext-diff", "-M", from, to, "--", .. paths]));
    }

    /// <summary>At least this many characters of such a diff, if it has them.</summary>
    public async Task<string> GetDiffStartAsync(string path, FileChange file, string from, string to, int length)
    {
        string[] paths = file.OriginalPath is null ? [file.Path] : [file.OriginalPath, file.Path];
        var result = await TryAsync(await GetRootAsync(path), [.. PlainDiff, "-M", from, to, "--", .. paths], outputLimit: length + 20_000);
        return result.Ok ? Hunks(result.Output) : throw new GitException(result.Message);
    }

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

    /// <summary>Every worktree of the repository, whoever made it, with the main one first. Paths are spelled as git does.</summary>
    public async Task<IReadOnlyList<Worktree>> ListWorktreesAsync(string repository)
    {
        var found = new List<Worktree>();
        var blocks = (await RunAsync(repository, ["worktree", "list", "--porcelain"])).ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < blocks.Length; i++)
        {
            var lines = blocks[i].Split('\n');
            string? Value(string name) => lines.FirstOrDefault(l => l == name || l.StartsWith(name + " ", StringComparison.Ordinal)) is { } line ? line[name.Length..].TrimStart(' ') : null;
            if (Value("worktree") is not { Length: > 0 } path || Value("bare") is not null) continue; // Nothing is checked out in a bare one.
            var branch = Value("branch");
            found.Add(new Worktree(Path.GetFullPath(path), branch?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? branch[11..] : branch, Value("HEAD"), i == 0, Value("locked") is not null));
        }
        return found;
    }

    /// <summary>
    /// Tells whether two paths lead to the same checkout, even when they are spelled differently: what the .git file of a
    /// worktree names, which is its own, and otherwise the folder that has the .git entry.
    /// </summary>
    public static string GetCheckoutKey(string path)
    {
        if (!Directory.Exists(path)) return path;
        for (var folder = new DirectoryInfo(path); folder is not null && !ShellEnvironment.IsCeiling(folder.FullName); folder = folder.Parent)
        {
            var entry = Path.Combine(folder.FullName, ".git");
            if (Directory.Exists(entry)) return WithoutLinks(folder.FullName);
            if (!File.Exists(entry)) continue;
            try
            {
                // The path can be relative, as in submodules, and then says nothing without the folder.
                if (File.ReadAllText(entry).Trim() is ['g', 'i', 't', 'd', 'i', 'r', ':', .. var named]) return WithoutLinks(Path.GetFullPath(named.Trim(), folder.FullName));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            return WithoutLinks(folder.FullName);
        }
        return path;
    }

    static string WithoutLinks(string folder)
    {
        if (Path.GetDirectoryName(folder) is not { } parent) return folder;
        var path = Path.Combine(WithoutLinks(parent), Path.GetFileName(folder));
        try { return Directory.ResolveLinkTarget(path, returnFinalTarget: true) is { } target ? WithoutLinks(target.FullName) : path; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return path; }
    }

    /// <summary>Connects worktrees with a repository that was moved.</summary>
    public Task RepairWorktreesAsync(string repository, IReadOnlyList<string> worktrees) => LockedAsync(repository, () => RunAsync(repository, ["worktree", "repair", .. worktrees]));

    /// <summary>
    /// The folder of the repository that a worktree belongs to, as the worktree's own files say. Null when it is gone.
    /// </summary>
    public static string? FindRepository(string worktree)
    {
        try
        {
            // ".git" is a file that names <repository>/.git/worktrees/<name>, which in turn names the shared folder.
            if (File.ReadAllText(Path.Combine(worktree, ".git")).Trim() is not ['g', 'i', 't', 'd', 'i', 'r', ':', .. var named]) return null;
            var own = Path.GetFullPath(named.Trim(), worktree);
            var shared = Path.GetFullPath(File.ReadAllText(Path.Combine(own, "commondir")).Trim(), own).TrimEnd(Path.DirectorySeparatorChar);
            if (!Directory.Exists(shared)) return null;
            return Path.GetFileName(shared) == ".git" ? Path.GetDirectoryName(shared) : shared;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Tells early whether a worktree would be kept, before anything that works in it is ended for the removal.</summary>
    /// <exception cref="GitException">Why it would be kept.</exception>
    public async Task CheckRemovableAsync(string directory)
    {
        if (!Directory.Exists(directory)) return;
        if ((await GetStatusAsync(directory)).Files.Count > 0) throw new GitException("It has uncommitted changes.");
        if (Lines(await RunAsync(directory, ["ls-files", "--stage"])).Any(l => l.StartsWith("160000 ", StringComparison.Ordinal))) throw new GitException("It has submodules, and git does not remove worktrees that do.");
        await CheckCommitsAsync(directory);
    }

    /// <summary>Returns the branch of a worktree. Without one, some branch or tag has to hold its commits.</summary>
    async Task<string?> CheckCommitsAsync(string directory)
    {
        if (await TryAsync(directory, ["symbolic-ref", "--quiet", "--short", "HEAD"]) is { Ok: true } head) return head.Output.Trim();
        if ((await RunAsync(directory, ["for-each-ref", "--count=1", "--contains", "HEAD"])).Trim().Length == 0)
            throw new GitException("The worktree has commits that are on no branch.");
        return null;
    }

    /// <summary>Whether the repository still has an entry for a worktree, also when the worktree's folder is gone. Does not start git.</summary>
    public static bool HasWorktreeEntry(string repository, string worktree)
    {
        try
        {
            var key = GetCheckoutKey(repository); // The folder with .git in it, or what the .git file of a linked worktree names.
            var shared = Path.Combine(key, ".git");
            if (!Directory.Exists(shared)) shared = File.Exists(Path.Combine(key, "commondir")) ? Path.GetFullPath(File.ReadAllText(Path.Combine(key, "commondir")).Trim(), key) : key;
            var entries = Path.Combine(shared, "worktrees");
            var wanted = WithoutLinks(Path.GetFullPath(worktree));
            return Directory.Exists(entries) && Directory.GetDirectories(entries).Select(e => (Entry: e, File: Path.Combine(e, "gitdir"))).Where(e => File.Exists(e.File))
                .Any(e => Path.GetDirectoryName(Path.GetFullPath(File.ReadAllText(e.File).Trim(), e.Entry)) is { } folder && WithoutLinks(folder) == wanted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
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
            branch = await CheckCommitsAsync(directory);
        }
        else
        {
            // Git's entry is then the last thing that holds the commits. Our path can be spelled differently than git's, so the name has to do.
            foreach (var gone in (await ListWorktreesAsync(repository)).Where(w => w is { IsMissing: true, Branch: null, Head: not null } && Path.GetFileName(w.Path) == Path.GetFileName(directory)))
                if ((await TryAsync(repository, ["cat-file", "-e", $"{gone.Head}^{{commit}}"])).Ok && (await RunAsync(repository, ["for-each-ref", "--count=1", "--contains", gone.Head!])).Trim().Length == 0)
                    throw new GitException($"It has commits that are on no branch. To keep them, run: git branch <name> {gone.Head![..10]}");
        }
        await RemoveFolderAsync(repository, directory);
        if (branch?.StartsWith("switchyard/", StringComparison.Ordinal) == true) await TryAsync(repository, ["branch", "-d", "--", branch]);
        return directory;
    });

    /// <summary>
    /// Windows keeps a folder for a moment after a program that worked in it has ended. Git has emptied it by then, and
    /// reports an error although nothing is left but the folder.
    /// </summary>
    async Task RemoveFolderAsync(string repository, string directory, params string[] options)
    {
        try { await RunAsync(repository, ["worktree", "remove", .. options, directory], TimeSpan.FromMinutes(2)); }
        catch (GitException) when (IsEmptied(directory))
        {
            for (var i = 0; i < 20 && Directory.Exists(directory); i++)
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
            }
            await TryAsync(repository, ["worktree", "prune"]);
        }
    }

    static bool IsEmptied(string directory)
    {
        try { return Directory.Exists(directory) && !Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Removes a worktree with everything in it, also what was never committed, and its branch when Switchyard made that.</summary>
    public Task DiscardWorktreeAsync(string repository, string directory) => LockedAsync(repository, async () =>
    {
        var branch = Directory.Exists(directory) && await TryAsync(directory, ["symbolic-ref", "--quiet", "--short", "HEAD"]) is { Ok: true } head ? head.Output.Trim() : null;
        await RemoveFolderAsync(repository, directory, "--force");
        if (branch?.StartsWith("switchyard/", StringComparison.Ordinal) == true) await RunAsync(repository, ["branch", "-D", "--", branch]);
        return directory;
    });

    /// <summary>
    /// Copies what a worktree changed since it left the other folder's branch, committed or not, into that folder's
    /// files. All of it or, when something does not fit, nothing. Returns how many files that were.
    /// </summary>
    public Task<int> CopyChangesAsync(string worktree, string target) => LockedAsync(target, async () =>
    {
        var root = await GetRootAsync(target);
        var head = (await RunAsync(root, ["rev-parse", "HEAD"])).Trim();
        if (await TryAsync(worktree, ["merge-base", "HEAD", head]) is not { Ok: true } shared) throw new GitException("The two folders have no history in common.");
        var now = await SnapshotAsync(worktree) ?? throw new GitException("The worktree is gone.");
        var start = $"{shared.Output.Trim()}^{{tree}}";
        var files = await CompareSnapshotsAsync(worktree, start, now);
        if (files.Count == 0) throw new GitException("There is nothing to copy.");
        var folder = Directory.CreateTempSubdirectory("switchyard-copy-").FullName;
        try
        {
            var patch = Path.Combine(folder, "changes.patch"); // Through a file, because not every file is valid text.
            await RunAsync(worktree, ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", "--binary", "--full-index", "--no-renames", $"--output={patch}", start, now], TimeSpan.FromMinutes(2));
            var applied = await TryAsync(root, ["apply", "--whitespace=nowarn", patch], TimeSpan.FromMinutes(2));
            if (!applied.Ok) throw new GitException($"Nothing was copied, because the changes do not fit onto the files in {root}:\n{applied.Message}");
        }
        finally { Directory.Delete(folder, true); }
        return files.Count;
    });

    /// <summary>Subjects of the commits on this branch that the base branch does not have.</summary>
    public async Task<IReadOnlyList<string>> GetBranchCommitsAsync(string path, string baseBranch, string? remote = "origin")
    {
        foreach (var reference in (string[])[$"refs/remotes/{remote}/{baseBranch}", $"refs/heads/{baseBranch}"])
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

    /// <summary>For a branch and its folder: like a slug, but it does not end in the middle of a word unless the first one is too long.</summary>
    public static string BranchSlug(string text)
    {
        const int limit = 40;
        var name = "";
        foreach (var word in Words(text))
        {
            if (name.Length == 0) name = word.Length <= limit ? word : word[..limit];
            else if (name.Length + 1 + word.Length <= limit) name += $"-{word}";
            else break;
        }
        return name.Length > 0 ? name : "thread";
    }

    /// <summary>The words that a branch can be named with, in lower case. An apostrophe does not split one.</summary>
    internal static string[] Words(string text) =>
        new string([.. text.ToLowerInvariant().Where(c => c is not ('\'' or '’')).Select(c => char.IsAsciiLetterOrDigit(c) ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
