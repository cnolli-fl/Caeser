using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Caeser.Core;

public enum DownloadSource { Video, Spotify }
public enum VideoFormat { Automatic, Mp4, WebM, Mp3 }
public enum VideoQuality { Best, P2160, P1440, P1080, P720, P480 }

public static partial class DownloadInput
{
    public static bool IsSpotify(string text) =>
        text.Trim().StartsWith("spotify:", StringComparison.OrdinalIgnoreCase) ||
        (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) &&
         uri.Host.Equals("open.spotify.com", StringComparison.OrdinalIgnoreCase));

    public static Uri Validate(string text, DownloadSource source)
    {
        var value = text.Trim();
        if (value.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = value.Split(':');
            if (parts.Length != 3) throw new ArgumentException(SpotifyError);
            value = $"https://open.spotify.com/{parts[1]}/{parts[2]}";
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && uri.Scheme != "http") ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Cole um link completo começando com https://.");

        if (source == DownloadSource.Video)
        {
            if (IsSpotify(value))
                throw new ArgumentException("Selecione Spotify para buscar esta música no YouTube.");
            return uri;
        }
        if (!uri.Host.Equals("open.spotify.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort)
            throw new ArgumentException(SpotifyError);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 0 && segments[0].StartsWith("intl-", StringComparison.Ordinal))
            segments = segments[1..];
        if (segments.Length != 2 ||
            segments[0] is not ("track" or "album" or "playlist") ||
            !SpotifyId().IsMatch(segments[1]))
            throw new ArgumentException(SpotifyError);
        return new Uri($"https://open.spotify.com/{segments[0]}/{segments[1]}");
    }

    private const string SpotifyError =
        "Cole um link público de música, álbum ou playlist de open.spotify.com. Links privados e links curtos não são suportados.";
    [GeneratedRegex("^[A-Za-z0-9]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex SpotifyId();
}

public sealed record DownloadRequest(
    Uri Url, string Destination, DownloadSource Source,
    VideoQuality Quality = VideoQuality.Best, VideoFormat Format = VideoFormat.Automatic, Uri? MatchedUrl = null, string? FileName = null, Clip? Clip = null)
{
    /// <summary>Quem baixa de fato: um recorte do Spotify usa o yt-dlp na versão encontrada no YouTube.</summary>
    [JsonIgnore] public DownloadSource Extractor => Clip != null ? DownloadSource.Video : Source;

    private string DefaultName => Clip == null ? "%(title)s.%(ext)s" :
        $"%(title)s [{Clip.Interval}{(Format == VideoFormat.Mp3 ? " áudio" : "")}].%(ext)s";

    public IReadOnlyList<string> VideoArguments(string toolsDirectory)
    {
        var target = Source == DownloadSource.Spotify
            ? MatchedUrl ?? throw new InvalidOperationException("A faixa precisa ser localizada no YouTube antes de cortar.")
            : Url;
        var args = new List<string>
        {
            "--ignore-config", "--newline", "--no-quiet", "--progress", "--no-playlist",
            "--windows-filenames",
            "--no-overwrites", "--no-simulate", "--print", "before_dl:CAESER_TITLE:%(title)j",
            "--print", "after_move:CAESER_FILE:%(filepath)j",
            "--ffmpeg-location", toolsDirectory,
            "--js-runtimes", $"deno:{Path.Combine(toolsDirectory, "deno.exe")}",
            "--paths", Destination, "-o", FileName == null ? DefaultName : FileName.Replace("%", "%%") + ".%(ext)s",
            "--progress-template",
            "download:download:%(progress._percent_str)s|%(progress._downloaded_bytes_str)s|%(progress._total_bytes_str)s|%(progress._speed_str)s|%(progress._eta)s",
            "-f", FormatSelector()
        };
        switch (Format)
        {
            case VideoFormat.Mp4: args.AddRange(["--merge-output-format", "mp4"]); break;
            case VideoFormat.WebM: args.AddRange(["--merge-output-format", "webm"]); break;
            case VideoFormat.Mp3: args.AddRange(["-x", "--audio-format", "mp3", "--audio-quality", "0"]); break;
        }
        if (Clip != null)
        {
            var minimum = Clip.End is { } end ? end - 1 : Clip.Start;
            args.AddRange(["--match-filters", $"!is_live & duration >? {minimum}",
                "--download-sections", Clip.Section, "--force-keyframes-at-cuts"]);
            // Reencode no ponto de corte para o trecho não carregar pacotes anteriores a ele.
            if (Format == VideoFormat.Mp3)
                args.AddRange(["--downloader-args", "ffmpeg_o:-vn -c:a libmp3lame -q:a 0 -f mp3", "--add-metadata"]);
            else
                args.AddRange(["--downloader-args", "ffmpeg_o:-c:v libx264 -preset veryfast -crf 18 -c:a aac"]);
        }
        args.AddRange(["--", target.AbsoluteUri]);
        return args;
    }

    public IReadOnlyList<string> SpotifyArguments(string ffmpeg, string errorReport) =>
    [
        "download", PreviewService.IsYouTube(MatchedUrl) ? $"{MatchedUrl!.AbsoluteUri}|{Url.AbsoluteUri}" : Url.AbsoluteUri,
        "--audio", "youtube", "youtube-music",
        "--format", "mp3", "--bitrate", "0",
        "--ffmpeg", ffmpeg,
        "--output", FileName == null ? "{artists} - {title} [{track-id}].{output-ext}" : FileName + ".{output-ext}",
        "--threads", "1", "--overwrite", "skip",
        "--simple-tui", "--headless", "--max-retries", "2",
        "--log-level", "INFO", "--log-format", "SPOTDL|%(levelname)s|%(message)s",
        "--save-errors", errorReport, "--lyrics"
    ];

    public string FormatSelector()
    {
        int? height = Quality switch
        {
            VideoQuality.P2160 => 2160, VideoQuality.P1440 => 1440,
            VideoQuality.P1080 => 1080, VideoQuality.P720 => 720,
            VideoQuality.P480 => 480, _ => null
        };
        var h = height.HasValue ? $"[height<={height}]" : "";
        return Format switch
        {
            VideoFormat.Mp3 => "bestaudio/best",
            VideoFormat.Mp4 when Clip != null => $"bv{h}[ext=mp4]+ba[ext=m4a]/b{h}[ext=mp4]",
            VideoFormat.Mp4 =>
                $"bv*{h}[ext=mp4][vcodec^=avc1]+ba[ext=m4a]/bv*{h}[ext=mp4]+ba[ext=m4a]/b{h}[ext=mp4]/b{h}",
            VideoFormat.WebM => $"bv*{h}[ext=webm]+ba[ext=webm]/bv*{h}+ba/b{h}",
            _ => $"bv*{h}+ba/b{h}"
        };
    }
}

public static class OutputName
{
    public static string? Validate(string? text)
    {
        var name = text?.Trim() ?? "";
        if (name.Length == 0) return null;
        foreach (var extension in new[] { ".mp4", ".mp3", ".webm", ".m4a", ".mkv" })
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            { name = name[..^extension.Length]; break; }
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (name.Length is 0 or > 120 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => char.IsControl(c) || "/\\:*?\"<>|{}".Contains(c)) ||
            new[] { "CON", "PRN", "AUX", "NUL" }.Contains(stem) ||
            Enumerable.Range(1, 9).Any(n => stem == $"COM{n}" || stem == $"LPT{n}"))
            throw new ArgumentException("Escolha um nome de até 120 caracteres, sem barras ou caracteres especiais de arquivo.");
        return name;
    }
}
