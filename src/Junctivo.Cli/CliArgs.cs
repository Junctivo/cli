namespace Junctivo.Cli;

/// <summary>
/// A tiny hand-rolled flag parser — no System.CommandLine, no CommandLineParser.
/// Tokens after the verb are <c>--key value</c> pairs, bare <c>--flag</c>
/// booleans, or repeatable <c>--key value</c> (e.g. <c>--capability a=b
/// --capability c=d</c>). A value that itself looks like a flag is never consumed
/// as another flag's argument, so a missing value reads as an absent key rather
/// than swallowing the next flag.
/// </summary>
public sealed class CliArgs
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    private CliArgs()
    {
    }

    public static CliArgs Parse(ReadOnlySpan<string> tokens)
    {
        var args = new CliArgs();
        for (var i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            string key = token[2..];
            if (i + 1 < tokens.Length && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                if (!args._values.TryGetValue(key, out List<string>? list))
                {
                    list = [];
                    args._values[key] = list;
                }

                list.Add(tokens[i + 1]);
                i++;
            }
            else
            {
                args._flags.Add(key);
            }
        }

        return args;
    }

    /// <summary>First value for <paramref name="key"/>, or null.</summary>
    public string? Get(string key) =>
        _values.TryGetValue(key, out List<string>? list) ? list[0] : null;

    /// <summary>Every value for a repeatable <paramref name="key"/>.</summary>
    public IReadOnlyList<string> GetAll(string key) =>
        _values.TryGetValue(key, out List<string>? list) ? list : [];

    /// <summary>True if the bare flag or a valued key is present.</summary>
    public bool Has(string key) => _flags.Contains(key) || _values.ContainsKey(key);
}
