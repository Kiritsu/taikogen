namespace TaikoMapper.Web;

/// <summary>Where the site keeps its few files: paired PCs, sign-in keys, and jobs' songs and results while they last.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>The data folder (<c>Storage:DataPath</c>); default %LOCALAPPDATA%/TaikoMapper/web.</summary>
    public string DataPath { get; set; } = "";

    /// <summary>How long a job's song and .osz are kept before they are deleted (<c>Storage:KeepJobsMinutes</c>).</summary>
    public int KeepJobsMinutes { get; set; } = 60;
}
