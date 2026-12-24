using System.Collections.Frozen;

namespace Switchyard.App.Controls;

public enum TokenKind { Comment, String, Number, Keyword }

public readonly record struct Token(int Start, int Length, TokenKind Kind);

/// <summary>
/// Colours comments, strings, numbers and keywords, one line at a time. It knows families of languages rather than
/// their grammars, which is enough to read by and never slows a long diff down.
/// </summary>
public sealed class Highlighter
{
    readonly string[] _line;
    readonly (string Open, string Close)? _block;
    readonly string _quotes;
    readonly FrozenSet<string> _words;

    Highlighter(string[] line, (string, string)? block, string quotes, string words, bool ignoreCase = false)
    {
        (_line, _block, _quotes) = (line, block, quotes);
        _words = words.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    static readonly Highlighter Braces = new(["//"], ("/*", "*/"), "\"'`", """
        abstract as async await base bool boolean break byte case catch char class const constexpr continue crate def default defer delegate delete do double else enum event explicit export extends extern
        false final finally float fn for foreach from func function get go goto guard if impl implements implicit import in init inline instanceof int interface internal is let lock long loop match mod module mut
        namespace native new nil null nullptr object operator out override package params partial private protected protocol pub public range readonly record ref required return sealed self set short signed sizeof
        static string struct super switch synchronized template this throw throws trait true try type typedef typename typeof uint undefined union unsafe unsigned use using val var virtual void volatile when where while with yield
        """.ReplaceLineEndings(" "));
    static readonly Highlighter Python = new(["#"], null, "\"'", "False None True and as assert async await break class continue def del elif else except finally for from global if import in is lambda match case nonlocal not or pass raise return self try while with yield");
    static readonly Highlighter Ruby = new(["#"], null, "\"'`", "alias and begin break case class def do else elsif end ensure false for if in module next nil not or redo require rescue retry return self super then true undef unless until when while yield");
    static readonly Highlighter Shell = new(["#"], null, "\"'", "case do done elif else esac exit export fi for function if in local return set shift source then unset until while");
    static readonly Highlighter Data = new(["#"], null, "\"'", "true false null yes no on off");
    static readonly Highlighter Json = new(["//"], ("/*", "*/"), "\"", "true false null");
    static readonly Highlighter Sql = new(["--"], ("/*", "*/"), "'\"", "add all alter and as asc begin between by case check column commit constraint create cross default delete desc distinct drop else end exists foreign from full group having if in index inner insert into is join key left like limit not null offset on or order outer primary references returning right rollback select set table then transaction union unique update values view when where with", ignoreCase: true);
    static readonly Highlighter Lua = new(["--"], ("--[[", "]]"), "\"'", "and break do else elseif end false for function goto if in local nil not or repeat return then true until while");
    static readonly Highlighter Css = new([], ("/*", "*/"), "\"'", "important media import supports keyframes");
    static readonly Highlighter Markup = new([], ("<!--", "-->"), "\"", "");

    /// <summary>Takes a path or the name after a code fence. Null when the language is not known.</summary>
    public static Highlighter? For(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var file = Path.GetFileName(name.Trim()).ToLowerInvariant();
        if (file is "dockerfile" or "makefile" or ".gitignore" or ".env") return Shell;
        var kind = Path.GetExtension(file) is { Length: > 1 } extension ? extension[1..] : file;
        return kind switch
        {
            "c" or "h" or "cc" or "cpp" or "cxx" or "hpp" or "c++" or "m" or "mm" or "cs" or "csharp" or "c#" or "java" or "kt" or "kts" or "kotlin" or "swift" or "go" or "golang" or "rs" or "rust" or "js" or "mjs" or "cjs" or "jsx"
                or "javascript" or "ts" or "mts" or "cts" or "tsx" or "typescript" or "php" or "dart" or "scala" or "groovy" or "gradle" or "proto" or "zig" or "sol" => Braces,
            "py" or "pyi" or "python" => Python,
            "rb" or "ruby" or "ex" or "exs" or "elixir" => Ruby,
            "sh" or "bash" or "zsh" or "fish" or "shell" or "ps1" or "powershell" => Shell,
            "yml" or "yaml" or "toml" or "ini" or "conf" or "cfg" or "properties" or "tf" => Data,
            "json" or "jsonc" or "json5" => Json,
            "sql" => Sql,
            "lua" => Lua,
            "css" or "scss" or "less" => Css,
            "html" or "htm" or "xml" or "axaml" or "xaml" or "svg" or "vue" or "svelte" or "csproj" or "props" or "targets" or "slnx" or "plist" => Markup,
            _ => null,
        };
    }

    /// <summary>Set <paramref name="inBlock"/> to false before the first line; it carries a comment over to the next.</summary>
    public List<Token> Scan(string text, ref bool inBlock)
    {
        var tokens = new List<Token>();
        for (var i = 0; i < text.Length;)
        {
            if (_block is { } block && (inBlock || Starts(text, i, block.Open)))
            {
                var end = text.IndexOf(block.Close, inBlock ? i : i + block.Open.Length, StringComparison.Ordinal);
                inBlock = end < 0;
                var stop = end < 0 ? text.Length : end + block.Close.Length;
                tokens.Add(new(i, stop - i, TokenKind.Comment));
                i = stop;
            }
            else if (_line.Any(l => Starts(text, i, l) && (l != "#" || i == 0 || char.IsWhiteSpace(text[i - 1]))))
            {
                tokens.Add(new(i, text.Length - i, TokenKind.Comment));
                break;
            }
            else if (_quotes.Contains(text[i]) && CloseOf(text, i) is > 0 and var close)
            {
                tokens.Add(new(i, close - i + 1, TokenKind.String));
                i = close + 1;
            }
            else if (char.IsLetterOrDigit(text[i]) || text[i] == '_')
            {
                var start = i;
                var number = char.IsAsciiDigit(text[i]);
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || number && text[i] == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))) i++;
                if (number) tokens.Add(new(start, i - start, TokenKind.Number));
                else if (_words.Contains(text[start..i])) tokens.Add(new(start, i - start, TokenKind.Keyword));
            }
            else i++;
        }
        return tokens;
    }

    static bool Starts(string text, int at, string what) => string.CompareOrdinal(text, at, what, 0, what.Length) == 0;

    /// <summary>-1 when the quote does not end on this line, as with an apostrophe in a sentence.</summary>
    static int CloseOf(string text, int at)
    {
        for (var i = at + 1; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == text[at]) return i;
        }
        return -1;
    }
}
