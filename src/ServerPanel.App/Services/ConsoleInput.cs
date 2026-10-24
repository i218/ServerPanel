namespace ServerPanel.App.Services;

public static class ConsoleInput
{
    public const int MaxLength = 2000;

    public static string Validate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength || text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("Console input must be one non-empty line of up to 2000 characters, without control characters.");
        return text; // Preserve meaningful spaces; never interpret as a panel shell command.
    }
}
