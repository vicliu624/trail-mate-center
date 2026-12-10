namespace TrailMateCenter.Maps.Tmap;

/// <summary>Publish a completed package beside other SD contents, without replacing an existing map.</summary>
public static class TmapSdPublisher
{
    public static async Task ReplaceAsync(string source, string destination, byte[] expectedBuild, CancellationToken token = default)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await PublishAsync(source, temporary, token);
            await using (var previous = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var build = new byte[16]; previous.Position = 72; await previous.ReadExactlyAsync(build, token);
                if (!build.SequenceEqual(expectedBuild)) throw new IOException("Map changed during production; original output preserved.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static async Task PublishAsync(string source, string destination, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Map already exists: " + destination);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".publish-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, token);
                await output.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
