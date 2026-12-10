using System.Text.Encodings.Web;
using System.Text.Json;

namespace HitlWorkflow.Cli;

/// <summary>Minimal parser: a command, positional values, "--name value" options, "--param k=v" and flags.</summary>
internal sealed class Arguments
{
    private static readonly HashSet<string> KnownFlags = ["--llm"];
    private static readonly HashSet<string> KnownOptions = ["--db", "--kb", "--drafts", "--run-id", "--comment", "--reason", "--param"];

    private readonly List<string> _positional = [];
    private readonly Dictionary<string, string> _options = [];

    public string? Command { get; private set; }
    public HashSet<string> Flags { get; } = [];
    public Dictionary<string, string> Params { get; } = [];
    public int PositionalCount => _positional.Count;

    public static Arguments Parse(string[] args)
    {
        var result = new Arguments();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (KnownFlags.Contains(arg))
            {
                result.Flags.Add(arg);
            }
            else if (KnownOptions.Contains(arg))
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"A opção {arg} precisa de um valor.");
                }

                var value = args[++i];
                if (arg == "--param")
                {
                    var eq = value.IndexOf('=');
                    if (eq <= 0)
                    {
                        throw new ArgumentException($"Use --param nome=valor (recebido '{value}').");
                    }

                    result.Params[value[..eq]] = value[(eq + 1)..];
                }
                else
                {
                    result._options[arg] = value;
                }
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal) && arg != "--help")
            {
                throw new ArgumentException($"Opção desconhecida '{arg}'.");
            }
            else if (result.Command is null)
            {
                result.Command = arg;
            }
            else
            {
                result._positional.Add(arg);
            }
        }

        return result;
    }

    public string Positional(int index, string description) =>
        index < _positional.Count ? _positional[index] : throw new ArgumentException($"Falta o argumento: {description}.");

    public string Option(string name, string fallback) => _options.GetValueOrDefault(name, fallback);

    public string? OptionOrNull(string name) => _options.GetValueOrDefault(name);
}

internal static class PrettyJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
