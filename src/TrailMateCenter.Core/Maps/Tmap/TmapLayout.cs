namespace TrailMateCenter.Maps.Tmap;

public static class TmapLayout
{
    public static string StylePath(string sdRoot, string fileName, string style)
    {
        if (style is not ("osm" or "terrain" or "satellite")) throw new ArgumentException("Unknown raster style.");
        return Path.Combine(Root(sdRoot), style, FileName(MapFileName(fileName), style));
    }
    public static string StylePath(string sdRoot, string fileName, string style, int minimumZoom, int maximumZoom)
    {
        if (minimumZoom < 0 || maximumZoom > 29 || minimumZoom > maximumZoom) throw new ArgumentException("Invalid zoom range.");
        var path = StylePath(sdRoot, fileName, style);
        var stem = System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(path), @"-z\d+(?:-\d+)?$", "");
        var zoom = minimumZoom == maximumZoom ? $"z{minimumZoom}" : $"z{minimumZoom}-{maximumZoom}";
        return Path.Combine(Path.GetDirectoryName(path)!, stem + "-" + zoom + ".tmap");
    }
    public static string StylePath(string sdRoot, string fileName, string style, uint zoomMask)
    {
        if (zoomMask == 0 || (zoomMask & 0xc0000000) != 0) throw new ArgumentException("Raster zoom coverage is missing or invalid.");
        return StylePath(sdRoot, fileName, style, System.Numerics.BitOperations.TrailingZeroCount(zoomMask),
            31 - System.Numerics.BitOperations.LeadingZeroCount(zoomMask));
    }
    public static string StylePath(string sdRoot, string fileName, string style, MapPackExportPlan plan)
    {
        var range = style switch { "terrain" => plan.Tmap?.TerrainZoomRange, "satellite" => plan.Tmap?.SatelliteZoomRange, _ => null };
        return StylePath(sdRoot, fileName, style, range?.MinimumZoom ?? plan.BaseLayers.MinimumZoom,
            range?.MaximumZoom ?? plan.BaseLayers.MaximumZoom);
    }
    public static string MapFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\')) throw new ArgumentException("Choose a map name without path separators.");
        return name.EndsWith(".tmap", StringComparison.OrdinalIgnoreCase) ? name : name + ".tmap";
    }
    public static string NavigationPath(string sdRoot, string packageName)
    {
        if (string.IsNullOrWhiteSpace(sdRoot)) throw new ArgumentException("Choose an SD output root.");
        if (string.IsNullOrWhiteSpace(packageName) || packageName is "." or ".." ||
            packageName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || packageName.Contains('/') || packageName.Contains('\\'))
            throw new ArgumentException("Choose a map name without path separators.");
        var stem = packageName.EndsWith(".tmap", StringComparison.OrdinalIgnoreCase) ? packageName[..^5] : packageName;
        if (string.IsNullOrWhiteSpace(stem)) throw new ArgumentException("Choose a map name.");
        if (!stem.EndsWith("-navigation", StringComparison.OrdinalIgnoreCase)) stem += "-navigation";
        return Path.Combine(Path.GetFullPath(sdRoot), "maps", "navigation", stem + ".tmap");
    }

    public static string NewProductionDirectory(string kind)
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TrailMateCenter", "production", kind + "-" + Guid.NewGuid().ToString("N"));
    }

    public static string FontRootForPackage(string package)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(package))!;
        if (Path.GetFileName(directory) is "osm" or "terrain" or "satellite" &&
            Path.GetFileName(Path.GetDirectoryName(directory)) == "tmap") directory = Path.GetDirectoryName(directory)!;
        if (Path.GetFileName(directory) is "tmap" or "navigation") directory = Path.GetDirectoryName(directory)!;
        if (Path.GetFileName(directory) == "maps") directory = Path.GetDirectoryName(directory)!;
        return directory;
    }
    public static string Root(string destination)
    {
        destination = Path.GetFullPath(destination);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(destination));
        if (name.Equals("tmap", StringComparison.OrdinalIgnoreCase)) return destination;
        return name.Equals("maps", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(destination, "tmap") : Path.Combine(destination, "maps", "tmap");
    }
    public static string FileName(string filename, string style)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        foreach (var existing in new[] { "osm", "terrain", "satellite" })
        {
            var at = stem.IndexOf("-" + existing + "-", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) return stem[..at] + "-" + style + stem[(at + existing.Length + 1)..] + ".tmap";
            if (stem.EndsWith("-" + existing, StringComparison.OrdinalIgnoreCase)) return stem[..^(existing.Length + 1)] + "-" + style + ".tmap";
        }
        var zoom = stem.LastIndexOf("-z", StringComparison.OrdinalIgnoreCase);
        return zoom >= 0 && zoom + 2 < stem.Length && char.IsAsciiDigit(stem[zoom + 2])
            ? stem[..zoom] + "-" + style + stem[zoom..] + ".tmap" : stem + "-" + style + ".tmap";
    }
}
