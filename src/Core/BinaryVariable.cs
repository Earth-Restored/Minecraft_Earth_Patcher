using System.Text.Json.Serialization;

#nullable disable
namespace MCEPatcher.Core;

public sealed class BinaryVariable
{
    public string File { get; set; }
    public string HexAddress
    {
        get => Address.ToString("x8");
        set => Address = Convert.ToInt32(value, 16);
    }
    [JsonIgnore]
    public int Address;
    public string TemplateString { get; set; }
    public bool PreserveCase { get; set; }
    public bool WriteLengthPrefix { get; set; } = true;
    public bool NullTerminated { get; set; } = true;
    public int? ExactLength { get; set; }
}
