using System.Diagnostics;
using System.IO;
using MetadataExtractor;

namespace RawForgeUI;

/// <summary>
/// Copies EXIF metadata from source CR3 file to destination DNG file.
/// </summary>
public static class ExifHelper
{
    /// <summary>
    /// Extracts EXIF data from a CR3 file and copies it to a DNG file using exiftool.
    /// Requires exiftool.exe to be available in PATH or common locations.
    /// </summary>
    /// <param name="sourceFilePath">Path to the source CR3 file</param>
    /// <param name="destinationFilePath">Path to the destination DNG file</param>
    /// <returns>True if EXIF copy succeeded, false otherwise</returns>
    public static async Task<bool> CopyExifAsync(string sourceFilePath, string destinationFilePath)
    {
        if (!File.Exists(sourceFilePath))
        {
            Debug.WriteLine($"Source file not found: {sourceFilePath}");
            return false;
        }

        if (!File.Exists(destinationFilePath))
        {
            Debug.WriteLine($"Destination file not found: {destinationFilePath}");
            return false;
        }

        // Try using exiftool if available
        var exiftoolPath = FindExiftool();
        if (exiftoolPath != null)
        {
            return await CopyExifWithExiftoolAsync(exiftoolPath, sourceFilePath, destinationFilePath);
        }

        // Fallback: manually read and write basic EXIF tags
        return CopyExifManually(sourceFilePath, destinationFilePath);
    }

    /// <summary>
    /// Copies EXIF using the exiftool command-line utility.
    /// </summary>
    private static async Task<bool> CopyExifWithExiftoolAsync(string exiftoolPath, string sourceFilePath, string destinationFilePath)
    {
        try
        {
            // Copy all metadata from source to destination
            var args = $@"-overwrite_original -TagsFromFile ""{sourceFilePath}"" -all:all ""{destinationFilePath}""";

            var psi = new ProcessStartInfo(exiftoolPath, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = psi };
            process.Start();
            await process.WaitForExitAsync();

            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error copying EXIF with exiftool: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Manually reads EXIF from CR3 and logs the available tags.
    /// This is a fallback when exiftool is not available.
    /// </summary>
    private static bool CopyExifManually(string sourceFilePath, string destinationFilePath)
    {
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(sourceFilePath);

            Debug.WriteLine($"EXIF data found in {sourceFilePath}:");
            foreach (var directory in directories)
            {
                foreach (var tag in directory.Tags)
                {
                    Debug.WriteLine($"  {directory.Name} - {tag.Name}: {tag.Description}");
                }
            }

            // Note: Direct EXIF writing to DNG requires either:
            // 1. exiftool command-line tool
            // 2. Complex TIFF/DNG binary manipulation
            // 3. A dedicated library like Magick.NET (requires ImageMagick)
            //
            // For now, we log the metadata that COULD be copied.
            // To actually write it, install exiftool from: https://exiftool.org/

            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error reading EXIF from {sourceFilePath}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Locates exiftool.exe in common locations.
    /// </summary>
    private static string? FindExiftool()
    {
        // Try PATH
        var envPath = Environment.GetEnvironmentVariable("PATH");
        if (envPath != null)
        {
            foreach (var pathDir in envPath.Split(';'))
            {
                var candidate = Path.Combine(pathDir, "exiftool.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }

        // Try common installation locations
        var commonLocations = new[]
        {
            @"C:\Program Files\exiftool\exiftool.exe",
            @"C:\Program Files (x86)\exiftool\exiftool.exe",
            @"C:\applications\ExifTool\exiftool.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "exiftool", "exiftool.exe"),
        };

        foreach (var location in commonLocations)
        {
            if (File.Exists(location)) return location;
        }

        return null;
    }
}
