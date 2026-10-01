using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

/// <summary>Persist literal configuration or reference names, never resolved secrets.</summary>
public static class ServiceEnvironment
{
    public static IReadOnlyList<ServiceEnvironmentVariable> Normalize(IEnumerable<ServiceEnvironmentVariable>? variables)
    {
        var result = new List<ServiceEnvironmentVariable>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in variables ?? [])
        {
            if (result.Count >= 128) throw new ArgumentException("A profile supports at most 128 environment variables.");
            if (variable is null || !IsValidName(variable.Name))
                throw new ArgumentException("Environment variable names must use letters, digits and underscores, starting with a letter or underscore (maximum 128 characters).");
            if (!names.Add(variable.Name)) throw new ArgumentException($"Duplicate environment variable: {variable.Name}.");
            if (variable.SourceVariable is not null)
            {
                if (!IsValidName(variable.SourceVariable))
                    throw new ArgumentException($"Invalid source variable name for {variable.Name}.");
                if (!string.IsNullOrEmpty(variable.Value))
                    throw new ArgumentException($"A secret reference cannot also store a value: {variable.Name}.");
                result.Add(new ServiceEnvironmentVariable(variable.Name, SourceVariable: variable.SourceVariable));
            }
            else
            {
                if (variable.Value is null || variable.Value.Length > 8192 || variable.Value.IndexOfAny(['\0', '\r', '\n']) >= 0)
                    throw new ArgumentException($"Invalid literal environment value for {variable.Name} (single line, maximum 8192 characters).");
                result.Add(variable);
            }
        }
        return result.ToArray();
    }

    public static IReadOnlyDictionary<string, string> Resolve(IEnumerable<ServiceEnvironmentVariable>? variables)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in Normalize(variables))
        {
            var value = variable.Value;
            if (variable.SourceVariable is { } source)
            {
                value = Environment.GetEnvironmentVariable(source);
                if (value is null && OperatingSystem.IsWindows())
                    value = Environment.GetEnvironmentVariable(source, EnvironmentVariableTarget.User)
                        ?? Environment.GetEnvironmentVariable(source, EnvironmentVariableTarget.Machine);
                if (string.IsNullOrEmpty(value))
                    throw new InvalidOperationException($"Required source variable {source} for {variable.Name} is missing or empty.");
                if (value.Contains('\0'))
                    throw new InvalidOperationException($"Source variable {source} cannot be passed to the process.");
            }
            result.Add(variable.Name, value);
        }
        return result;
    }

    public static IReadOnlyList<ServiceEnvironmentVariable> Parse(string literals, string references)
    {
        var result = new List<ServiceEnvironmentVariable>();
        ParseLines(literals, false, result);
        ParseLines(references, true, result);
        return Normalize(result);
    }

    public static string Format(IEnumerable<ServiceEnvironmentVariable>? variables, bool references) =>
        string.Join(Environment.NewLine, Normalize(variables)
            .Where(variable => (variable.SourceVariable is not null) == references)
            .Select(variable => $"{variable.Name}={variable.SourceVariable ?? variable.Value}"));

    private static void ParseLines(string text, bool references, List<ServiceEnvironmentVariable> result)
    {
        var lineNumber = 0;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var separator = line.IndexOf('=');
            if (separator < 1) throw new ArgumentException($"Expected NAME=VALUE on line {lineNumber} of {(references ? "secret references" : "ordinary variables")}.");
            var name = line[..separator].Trim();
            var value = line[(separator + 1)..];
            result.Add(references ? new ServiceEnvironmentVariable(name, SourceVariable: value.Trim())
                : new ServiceEnvironmentVariable(name, value));
        }
    }

    private static bool IsValidName(string? name) => !string.IsNullOrEmpty(name) && name.Length <= 128 &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}
