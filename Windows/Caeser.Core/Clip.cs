using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Caeser.Core;

/// <summary>Trecho de um vídeo ou áudio, em segundos inteiros. Sem <see cref="End"/>, vai até o fim.</summary>
public sealed partial record Clip(int Start, int? End = null)
{
    public int Start { get; init; } = Start >= 0 ? Start : throw new ArgumentException("Informe um início válido.");
    public int? End { get; init; } = End is null || End > Start ? End : throw new ArgumentException("O fim precisa ser depois do início.");

    [JsonIgnore] public string Title => End is null ? $"{Timestamp(Start)} até o fim" : $"{Timestamp(Start)} – {Timestamp(End.Value)}";
    /// <summary>Texto usado no nome do arquivo, como "80-110s" ou "80s até o fim".</summary>
    [JsonIgnore] public string Interval => End is null ? $"{Start}s até o fim" : $"{Start}-{End}s";
    [JsonIgnore] public string Section => $"*{Start}-{(End is null ? "inf" : End.Value.ToString())}";

    public static string Timestamp(int seconds)
    {
        var minutes = seconds / 60; var rest = seconds % 60; var hours = minutes / 60;
        return hours > 0 ? $"{hours}:{minutes % 60:00}:{rest:00}" : $"{minutes}:{rest:00}";
    }

    public static Clip Parse(string? start, string? end, double? duration = null)
    {
        var clip = new Clip(Seconds(start), string.IsNullOrWhiteSpace(end) ? null : Seconds(end));
        if (duration is > 0 and < 31536000 &&
            (clip.Start >= duration || (clip.End is { } stop && stop > Math.Ceiling(duration.Value))))
            throw new ArgumentException("Escolha um trecho dentro da duração disponível.");
        return clip;
    }

    private static int Seconds(string? text)
    {
        var value = text?.Trim() ?? "";
        if (!TimeFormat().IsMatch(value)) throw new ArgumentException(FormatError);
        var parts = value.Split(':');
        if (parts.Skip(1).Any(p => int.Parse(p) >= 60)) throw new ArgumentException(FormatError);
        return parts.Aggregate(0, (total, part) => total * 60 + int.Parse(part));
    }

    public const string FormatError = "Use mm:ss ou h:mm:ss, como 1:20.";

    /// <summary>Só um link por vez; no Spotify, uma faixa; no YouTube, um vídeo e não uma playlist.</summary>
    public static void ValidateSource(IReadOnlyList<(Uri Url, DownloadSource Source)> links)
    {
        if (links.Count != 1) throw new ArgumentException("Para cortar, deixe apenas um link no campo.");
        var (url, source) = links[0];
        if (source == DownloadSource.Spotify && !url.AbsolutePath.StartsWith("/track/", StringComparison.Ordinal))
            throw new ArgumentException("Para cortar no Spotify, cole o link de uma faixa.");
        if (source == DownloadSource.Video && PreviewService.IsYouTube(url) &&
            url.AbsolutePath.TrimEnd('/').Equals("/playlist", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Para cortar no YouTube, cole o link de um vídeo.");
    }

    /// <summary>Valida os links colados antes de aceitar um corte.</summary>
    public static void ValidateInput(string text, DownloadSource source)
    {
        var links = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        ValidateSource([.. links.Select(link =>
        {
            var origin = links.Length == 1 ? source : DownloadInput.IsSpotify(link) ? DownloadSource.Spotify : DownloadSource.Video;
            return (DownloadInput.Validate(link, origin), origin);
        })]);
    }

    [GeneratedRegex(@"^[0-9]{1,5}(:[0-9]{1,2}){1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeFormat();
}
