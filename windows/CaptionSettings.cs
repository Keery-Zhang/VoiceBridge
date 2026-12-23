using System.Text.Json;

namespace LiveCaptions;

enum CaptionWidth { Narrow, Standard, Wide }

sealed class CaptionSettings
{
    public bool FullText { get; init; }
    public bool Topmost { get; init; } = true;
    public bool ShowTranslation { get; init; } = true;
    public bool DistinguishSpeakers { get; init; } = true;
    public double FontPoints { get; init; } = 24;
    public int BackgroundIndex { get; init; }
    public double? BackgroundTransparency { get; init; }
    public string Language { get; init; } = "en";
    public double? Left { get; init; }
    public double? Top { get; init; }
    public double? Width { get; init; }
    public CaptionWidth? WidthPreset { get; init; }
    public int? FullRows { get; init; }
    public int? CompactRows { get; init; }
    public int? CompactTranslationRows { get; init; }

    public static CaptionSettings Load(string path)
    {
        try { return JsonSerializer.Deserialize<CaptionSettings>(File.ReadAllText(path)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CaptionSettings();
        }
    }

    public bool Save(string path)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}
