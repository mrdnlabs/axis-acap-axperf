using System.Text.Json.Serialization;

namespace Axperf.Server.Vapix;

/// <summary>
/// Subset of the JSON payload returned by /axis-cgi/basicdeviceinfo.cgi
/// (method=getAllProperties).  Only the fields we use are mapped.
/// </summary>
public sealed class BasicDeviceInfo
{
    [JsonPropertyName("Architecture")]      public string? Architecture       { get; set; }
    [JsonPropertyName("ProdNbr")]           public string? ProductNumber      { get; set; }
    [JsonPropertyName("ProdFullName")]      public string? ProductFullName    { get; set; }
    [JsonPropertyName("ProdShortName")]     public string? ProductShortName   { get; set; }
    [JsonPropertyName("ProdType")]          public string? ProductType        { get; set; }
    [JsonPropertyName("Soc")]               public string? Soc                { get; set; }
    [JsonPropertyName("SocSerialNumber")]   public string? SocSerialNumber    { get; set; }
    [JsonPropertyName("Brand")]             public string? Brand              { get; set; }
    [JsonPropertyName("Version")]           public string? FirmwareVersion    { get; set; }
    [JsonPropertyName("SerialNumber")]      public string? SerialNumber       { get; set; }
    [JsonPropertyName("BuildDate")]         public string? BuildDate          { get; set; }
}

/// <summary>
/// One element from the XML response of /axis-cgi/applications/list.cgi.
/// </summary>
public sealed class InstalledAcap
{
    public string Name      { get; init; } = "";
    public string NiceName  { get; init; } = "";
    public string Vendor    { get; init; } = "";
    public string Version   { get; init; } = "";
    public string Status    { get; init; } = "";  // Running / Stopped
    public string SignatureStatus { get; init; } = "";
    public string ConfigurationPage { get; init; } = "";
}
