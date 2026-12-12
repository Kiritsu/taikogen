namespace TaikoMapper.Remote;

/// <summary>
/// The names the website, its page and the agent agree on. A job goes: the page uploads the song
/// (<see cref="Routes.Jobs"/>) → the site tells the agent (<see cref="ToAgent.Assign"/>) → the agent downloads the
/// song, generates, reports progress, uploads the .osz and says it finished → the site tells the page. An analysis
/// goes the same way (<see cref="Routes.Analyses"/>, <see cref="ToAgent.Analyze"/>), with an
/// <see cref="AnalysisReport"/> for the .osz.
/// </summary>
public static class Protocol
{
    /// <summary>Bumped when a message changes shape; the site turns away agents that speak another version.</summary>
    public const int Version = 1;

    /// <summary>Hub methods the site calls on the agent.</summary>
    public static class ToAgent
    {
        /// <summary>A job to run: <see cref="JobAssignment"/>.</summary>
        public const string Assign = "Assign";

        /// <summary>A song to analyse: <see cref="AnalysisAssignment"/> (only to agents that can, <see cref="Features.Analysis"/>).</summary>
        public const string Analyze = "Analyze";
    }

    /// <summary>What an agent can do besides generating (<see cref="AgentInfo.Features"/>).</summary>
    public static class Features
    {
        /// <summary>Analyses songs for the analysis page (<see cref="ToAgent.Analyze"/>).</summary>
        public const string Analysis = "analysis";

        /// <summary>Generates with a BPM and offset set by hand (<see cref="JobRequest.Bpm"/>, <see cref="JobRequest.OffsetMs"/>); an older agent would silently detect them instead.</summary>
        public const string Timing = "timing";

        /// <summary>Reads beatmaps sent with a song to analyse (<see cref="AnalysisAssignment.Maps"/>) and reports them (<see cref="AnalysisReport.Maps"/>).</summary>
        public const string Maps = "maps";

        /// <summary>Fetches the song from a link (<see cref="JobRequest.SongUrl"/>) and names it (<see cref="JobProgress.Title"/>).</summary>
        public const string Links = "links";
    }

    /// <summary>Hub methods the agent calls on the site.</summary>
    public static class FromAgent
    {
        /// <summary>Who the agent is and what its model can do: <see cref="AgentInfo"/>. Sent on every (re)connection.</summary>
        public const string Hello = "Hello";

        /// <summary>A step of a running job: <see cref="JobProgress"/>.</summary>
        public const string Progress = "Progress";

        /// <summary>The job's .osz is uploaded: <see cref="JobResult"/>.</summary>
        public const string Finish = "Finish";

        /// <summary>The job failed: its id and a message for the person who started it.</summary>
        public const string Fail = "Fail";
    }

    /// <summary>Hub methods the site calls on the page.</summary>
    public static class ToBrowser
    {
        /// <summary>Whether the workspace's PC is connected: <see cref="AgentStatus"/>.</summary>
        public const string Agent = "Agent";

        /// <summary>A step of a running job: <see cref="JobProgress"/>.</summary>
        public const string Progress = "Progress";

        /// <summary>The job is done and its .osz can be downloaded: <see cref="JobResult"/>.</summary>
        public const string Finished = "Finished";

        /// <summary>The job failed: its id and a message.</summary>
        public const string Failed = "Failed";
    }

    /// <summary>HTTP and hub paths on the site.</summary>
    public static class Routes
    {
        public const string AgentHub = "/hubs/agent";
        public const string BrowserHub = "/hubs/browser";

        /// <summary>POST a pairing code (and the PC's name) to get the agent's token.</summary>
        public const string Pair = "/api/agent/pair";

        /// <summary>POST (page): start a job; GET: the workspace's recent jobs.</summary>
        public const string Jobs = "/api/jobs";

        /// <summary>POST (page): analyse a song.</summary>
        public const string Analyses = "/api/analyses";

        /// <summary>GET (page): where an analysis is (<c>JobStage</c>, error).</summary>
        public static string Analysis(string jobId) => $"/api/analyses/{jobId}";

        /// <summary>GET (page): a finished analysis's <see cref="AnalysisReport"/>.</summary>
        public static string AnalysisResult(string jobId) => $"/api/analyses/{jobId}/result";

        /// <summary>GET (agent): the job's song.</summary>
        public static string JobAudio(string jobId) => $"/api/agent/jobs/{jobId}/audio";

        /// <summary>GET (agent): one of the beatmaps sent with a song to analyse (<see cref="AnalysisAssignment.Maps"/>), from 0.</summary>
        public static string JobMap(string jobId, int index) => $"/api/agent/jobs/{jobId}/maps/{index}";

        /// <summary>PUT (agent): the job's .osz (an analysis: its <see cref="AnalysisReport"/>), before <see cref="FromAgent.Finish"/>.</summary>
        public static string JobUpload(string jobId) => $"/api/agent/jobs/{jobId}/result";

        /// <summary>GET (agent): the site's model, as <see cref="ModelInfo"/> (404 when the site has none).</summary>
        public const string Model = "/api/agent/model";

        /// <summary>GET (agent): one of the model's files (<see cref="ModelInfo.Files"/>).</summary>
        public static string ModelFile(string file) => $"/api/agent/model/{file}";

        /// <summary>GET (page): the agent for Windows, when the site hosts it.</summary>
        public const string AgentDownload = "/download/agent";

        /// <summary>GET (agent): the agent the site hands out, as <see cref="AgentRelease"/> (404 when it hosts none).</summary>
        public const string Release = "/api/agent/release";

        /// <summary>GET (agent): that agent's file, for an older agent to replace itself with.</summary>
        public const string ReleaseFile = "/api/agent/release/file";
    }
}
