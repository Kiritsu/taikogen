using System.Reflection;
using System.Text.Json;

namespace TaikoMapper.Agent;

/// <summary>
/// What the agent remembers between runs, in the user's profile (%APPDATA%/TaikoMapper/agent.json): the site, the
/// token it got when pairing (a secret: it lets anyone act as this PC for your browser), an optional local model, and
/// whether to open finished mapsets in osu!.
/// </summary>
public sealed class AgentSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string? Server { get; set; }
    public string? Token { get; set; }
    public string? AgentId { get; set; }

    /// <summary>A model on this PC to use instead of the site's (null: the site's).</summary>
    public string? ModelPath { get; set; }

    /// <summary>Open each finished .osz in osu! (default yes).</summary>
    public bool ImportIntoOsu { get; set; } = true;

    /// <summary>The settings file; TAIKOMAPPER_AGENT_SETTINGS overrides it (e.g. to run a second agent for testing).</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("TAIKOMAPPER_AGENT_SETTINGS") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaikoMapper", "agent.json");

    /// <summary>The site this build was made for (<c>-p:AgentServer=…</c> when publishing), if any.</summary>
    public static string? BuiltInServer =>
        typeof(AgentSettings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "TaikoMapper.DefaultServer")?.Value is { Length: > 0 } server ? server : null;

    public static AgentSettings Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(path)) ?? new AgentSettings() : new AgentSettings();

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}
