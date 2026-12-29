using System.Runtime.CompilerServices;
using System.Text;
using TrailMateCenter.Storage;

namespace TrailMateCenter.Aprs;

internal static class AprsIsFeed
{
    internal static string Call(AprsSettings settings) => settings.IgateSsid == 0 ? settings.IgateCallsign :
        $"{settings.IgateCallsign}-{settings.IgateSsid}";

    internal static string Login(AprsSettings settings)
    {
        var call = Call(settings);
        if (call.Length is 0 or > 9 || call.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
            settings.Passcode.Length == 0 || settings.Passcode.Any(c => c < 33 || c > 126) ||
            settings.Filter.Any(c => c < 32 || c > 126)) throw new InvalidDataException("Invalid APRS-IS login fields");
        var filter = string.IsNullOrWhiteSpace(settings.Filter) ? "" : $" filter {settings.Filter}";
        var line = $"user {call} pass {settings.Passcode} vers TrailMateCenter 0.1{filter}";
        if (line.Length > 510) throw new InvalidDataException("APRS-IS login length");
        return line;
    }

    internal static bool? LoginResult(string line, AprsSettings settings)
    {
        if (!line.StartsWith("# logresp ", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = line.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || !parts[2].Equals(Call(settings), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("APRS-IS login response mismatch");
        if (parts[3].Equals("unverified", StringComparison.OrdinalIgnoreCase)) return false;
        if (!parts[3].Equals("verified", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("APRS-IS login response");
        return settings.Passcode != "-1";
    }

    internal static async IAsyncEnumerable<string> Lines(Stream stream,
        [EnumeratorCancellation] CancellationToken token)
    {
        var buffer = new byte[2048];
        var line = new byte[511];
        int used = 0;
        bool overflow = false;
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] == 10)
                {
                    if (used > 0 && line[used - 1] == 13) used--;
                    if (used is > 0 and <= 510 && !overflow)
                        yield return Encoding.Latin1.GetString(line, 0, used);
                    overflow = false;
                    used = 0;
                }
                else if (used == line.Length) overflow = true;
                else line[used++] = buffer[i];
            }
        }
    }
}
