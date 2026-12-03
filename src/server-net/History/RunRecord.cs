using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Axperf.Server.Iperf;

namespace Axperf.Server.History;

/// <summary>
/// Top-level report.  JSON shape mirrors v0 (axperf-report/1) so any
/// downstream tooling that consumed the .ps1 output keeps working.
/// </summary>
public sealed class RunRecord
{
    [JsonPropertyName("run_id")] public string RunId { get; set; } = Guid.NewGuid().ToString("N");
    [JsonIgnore] public string? JsonPath { get; set; }
    [JsonIgnore] public string? MdPath { get; set; }
    [JsonPropertyName("schema")]       public string Schema       { get; set; } = "axperf-report/1";
    [JsonPropertyName("generated_at")] public string GeneratedAt  { get; set; } = "";
    [JsonPropertyName("camera")]       public string Camera       { get; set; } = "";
    [JsonPropertyName("iperf3_port")]  public int    IperfPort    { get; set; } = 5201;
    [JsonPropertyName("profile_id")]   public string ProfileId    { get; set; } = "";
    [JsonPropertyName("profile_name")] public string ProfileName  { get; set; } = "";

    [JsonPropertyName("device_app")]   public JsonNode? DeviceApp { get; set; }
    [JsonPropertyName("legs")]         public List<LegRecord> Legs { get; set; } = new();
    [JsonPropertyName("summary")]      public Dictionary<string, JsonNode?> Summary { get; set; } = new();
    [JsonPropertyName("errors")]       public List<string> Errors { get; set; } = new();

    /// <summary>Free-text tag.  Inline-editable in the UI.  Used to label
    /// runs for support workflows ("morning baseline", "after switch swap").</summary>
    [JsonPropertyName("tag")]          public string? Tag { get; set; }

    /// <summary>Longer free-text notes.  Inline-editable in the UI.</summary>
    [JsonPropertyName("notes")]        public string? Notes { get; set; }
}

public sealed class LegRecord
{
    [JsonPropertyName("name")]          public string Name { get; set; } = "";
    [JsonPropertyName("client")]        public ClientLeg Client { get; set; } = new();
    [JsonPropertyName("device")]        public JsonNode? Device { get; set; }
    [JsonPropertyName("error")]         public string? Error { get; set; }
}

public sealed class ClientLeg
{
    [JsonPropertyName("stderr")] public string Stderr { get; set; } = "";
    [JsonPropertyName("leg")]      public string Leg { get; set; } = "";
    [JsonPropertyName("argv")]     public List<string> Argv { get; set; } = new();
    [JsonPropertyName("exit_code")]public int ExitCode { get; set; }
    [JsonPropertyName("raw")]      public string Raw { get; set; } = "";
    [JsonPropertyName("json")]     public JsonNode? Json { get; set; }
}
