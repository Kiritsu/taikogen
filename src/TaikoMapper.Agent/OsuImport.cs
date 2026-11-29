using System.Diagnostics;

namespace TaikoMapper.Agent;

/// <summary>
/// Hands a finished mapset to osu!: keeps the .osz under Downloads/TaikoMapper and opens it with whatever opens .osz
/// files — osu!lazer and osu!stable both register themselves — which imports it.
/// </summary>
public static class OsuImport
{
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TaikoMapper");

    /// <summary>Copies the .osz into <paramref name="folder"/> as <paramref name="fileName"/>, adding " (2)", " (3)"… rather than overwriting.</summary>
    public static string Keep(string oszPath, string folder, string fileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(oszPath);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        Directory.CreateDirectory(folder);

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var destination = Path.Combine(folder, fileName);
        for (var n = 2; File.Exists(destination); n++)
            destination = Path.Combine(folder, $"{stem} ({n}){extension}");

        File.Copy(oszPath, destination);
        return destination;
    }

    /// <summary>Opens the file with the program the system associates with it; false when there is none.</summary>
    public static bool Open(string path)
    {
        try
        {
            var start = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(path) { UseShellExecute = true }
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { path } };
            using var process = Process.Start(start);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
