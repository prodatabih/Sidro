namespace Sidro.Data;

public sealed class SidroDataOptions
{
    public string DataDirectory { get; set; } = GetDefaultDataDirectory();
    public string DbPath => Path.Combine(DataDirectory, "sidro.db");
    public string BlobsDirectory => Path.Combine(DataDirectory, "blobs");
    public string FailedDirectory => Path.Combine(DataDirectory, "failed");
    public string TessdataDirectory { get; set; } = string.Empty;

    public static string GetDefaultDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "Sidro");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".local", "share", "sidro");
    }
}
