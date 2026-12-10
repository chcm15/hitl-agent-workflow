namespace HitlWorkflow.Cli;

/// <summary>
/// Reads KEY=VALUE lines from a local .env file. Only used with --llm; the process
/// environment is the fallback, so the offline mode never looks at any key.
/// </summary>
internal static class DotEnv
{
    public static Func<string, string?> Lookup(string path)
    {
        var values = new Dictionary<string, string>();
        if (File.Exists(path))
        {
            foreach (var line in File.ReadAllLines(path))
            {
                var trimmed = line.Trim();
                var eq = trimmed.IndexOf('=');
                if (trimmed.StartsWith('#') || eq <= 0)
                {
                    continue;
                }

                values[trimmed[..eq].Trim()] = trimmed[(eq + 1)..].Trim().Trim('"', '\'');
            }
        }

        return name => values.TryGetValue(name, out var value) && value.Length > 0
            ? value
            : Environment.GetEnvironmentVariable(name);
    }
}
