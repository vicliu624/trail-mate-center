using System.Diagnostics;
using System.Text.RegularExpressions;
using TrailMateCenter.Transport;

namespace TrailMateCenter.Services;

public sealed record RomDevice(string Port, string? Pnp, string Chip, string Mac)
{
    public string Label => $"{Port} · {Chip} · MAC {Mac}";
}

public sealed class FirmwareFlasher
{
    private readonly Func<string[], Task<string>> _run;
    public FirmwareFlasher() : this(RunTool) { }
    internal FirmwareFlasher(Func<string[], Task<string>> run) => _run = run;

    private static async Task<string> RunTool(string[] arguments)
    {
        var name = OperatingSystem.IsWindows() ? "esptool.exe" : "esptool";
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("esptool 5.x (PATH)");
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        info.Environment["NO_COLOR"] = "1";
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("esptool");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var log = (await output + "\n" + await error).Trim();
        if (process.ExitCode != 0)
            throw new IOException($"esptool {process.ExitCode}: {log[Math.Max(0, log.Length - 500)..]}");
        return log;
    }

    public async Task CheckToolAsync()
    {
        var output = await _run(["version"]);
        if (!Regex.IsMatch(output, @"(?m)^(?:esptool v)?5\.\d+\.\d+"))
            throw new NotSupportedException("esptool 5.x");
    }

    public static async Task EnterRomAsync(ManagementSession session, bool consent)
    {
        if (!consent) throw new InvalidOperationException("Bootloader confirmation required");
        var response = await session.RequestAsync(10, [true], session.Lifetime);
        if (response is not object?[] row || row is not [true])
            throw new InvalidDataException("Invalid bootloader acknowledgement");
    }

    public async Task<RomDevice> InspectAsync(FirmwareAsset asset, SerialPortInfo port)
    {
        FirmwareCatalog.Validate(asset);
        if (string.IsNullOrWhiteSpace(port.PortName) || port.PortName[0] is '-' or '@' || port.PortName.Any(char.IsControl))
            throw new InvalidDataException("Serial port");
        await CheckToolAsync();
        var output = await _run(["--chip", asset.Chip, "--port", port.PortName, "--before", "no-reset",
            "--after", "no-reset", "--no-stub", "read-mac"]);
        var macs = Regex.Matches(output, @"(?im)^(?:BASE )?MAC:\s*([0-9a-f]{2}(?::[0-9a-f]{2}){5})\s*$")
            .Select(m => m.Groups[1].Value.ToUpperInvariant()).Distinct().ToArray();
        if (macs.Length != 1 || macs[0] is "00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF")
            throw new InvalidDataException("ROM MAC");
        return new(port.PortName, port.PnpDeviceId, asset.Chip, macs[0]);
    }

    public async Task FlashAsync(FirmwareAsset asset, byte[] firmware, SerialPortInfo port,
        RomDevice reviewed, string confirmation)
    {
        if (confirmation != $"{asset.Target} {reviewed.Mac}") throw new InvalidOperationException("Confirm board and MAC");
        var bytes = firmware.ToArray();
        FirmwareCatalog.Verify(asset, bytes);
        if (!bytes.AsSpan(0x8000, 16).SequenceEqual(
            new byte[] { 0xaa, 0x50, 1, 2, 0, 0x90, 0, 0, 0, 0x50, 0, 0, 0x6e, 0x76, 0x73, 0 }))
            throw new InvalidDataException("Unexpected NVS partition");
        if (await InspectAsync(asset, port) != reviewed) throw new InvalidOperationException("ROM device changed");

        var temp = Directory.CreateTempSubdirectory("trailmate-flash-");
        var boot = Path.Combine(temp.FullName, "boot.bin");
        var app = Path.Combine(temp.FullName, "application.bin");
        try
        {
            // The merged image has an erased gap over NVS. Never send that range or the P4 reserved sectors.
            int start = asset.Chip == "esp32p4" ? 0x2000 : 0;
            await File.WriteAllBytesAsync(boot, bytes[start..0x9000]);
            await File.WriteAllBytesAsync(app, bytes[0xe000..]);
            var log = await _run(["--chip", asset.Chip, "--port", port.PortName, "--before", "no-reset",
                "--after", "hard-reset", "write-flash", $"0x{start:x}", boot, "0xe000", app]);
            if (Regex.Matches(log, "Hash of data verified", RegexOptions.IgnoreCase).Count < 2)
                throw new IOException("esptool verification incomplete");
        }
        finally
        {
            File.Delete(boot);
            File.Delete(app);
            temp.Delete();
        }
    }
}
