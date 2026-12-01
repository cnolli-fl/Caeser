using System.Text.Json;

namespace Caeser.Core;

public sealed record MediaPreview(Uri OriginalUrl, string Title, string Creator, string? Artwork,
    double? Duration, int Count = 1, Uri? MatchedUrl = null, string? MatchTitle = null)
{
    public string DurationText => Duration is > 0 and < 31536000
        ? TimeSpan.FromSeconds(Duration.Value).ToString(Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "";
}
public enum QueueState { Waiting, Downloading, Completed, Failed, Cancelled, Interrupted }
public sealed class LibraryItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private string title = "", detail = "Na fila";
    public Guid Id { get; set; } = Guid.NewGuid();
    public required DownloadRequest Request { get; set; }
    public MediaPreview? Preview { get; set; }
    public string Title { get => title; set { title = value; PropertyChanged?.Invoke(this, new(nameof(Title))); } }
    public QueueState State { get; set; }
    public string Detail { get => detail; set { detail = value; PropertyChanged?.Invoke(this, new(nameof(Description))); } }
    public List<string> Files { get; set; } = [];
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public bool Pending => State is QueueState.Waiting or QueueState.Downloading;
    public string Description => $"{(Request.Source == DownloadSource.Spotify ? "Spotify" : "YouTube")} · {FormatLabel}{(Request.Clip == null ? "" : " · ✂ " + Request.Clip.Title)}{(Request.FileName == null ? "" : " · " + Request.FileName)} · {Detail}";
    private string FormatLabel => Request.Format switch { VideoFormat.Automatic => "Automático", VideoFormat.Mp3 => "MP3", VideoFormat.Mp4 => "MP4", _ => "WebM" };
}
public sealed class DesktopLibrary
{
    public List<LibraryItem> Items { get; set; } = [];
    public bool Paused { get; set; }
    public Dictionary<DownloadSource, DownloadRequest> Preferences { get; set; } = [];
    public int AddToQueue(IReadOnlyList<DownloadRequest> requests, MediaPreview? preview = null)
    {
        var additions = new List<LibraryItem>();
        foreach (var request in requests)
        {
            if (Items.Concat(additions).Any(i => Key(i.Request) == Key(request) &&
                (i.Pending || i.State == QueueState.Completed && i.Files.Count > 0 && i.Files.All(File.Exists)))) continue;
            additions.Add(new() { Request = request, Title = preview?.OriginalUrl == request.Url ? preview.Title : request.Url.AbsoluteUri,
                Preview = preview?.OriginalUrl == request.Url ? preview : null });
        }
        if (Items.Count(i => i.Pending) + additions.Count > 100)
            throw new ArgumentException("A fila já tem 100 itens. Espere alguns terminarem.");
        Items.AddRange(additions);
        // A valid new request is an explicit start/resume action, unlike restoring the app.
        if (additions.Count > 0) Paused = false;
        return additions.Count;
    }
    public void Recover()
    {
        foreach (var item in Items.Where(i => i.State == QueueState.Downloading))
        { item.State = QueueState.Interrupted; item.Detail = "Interrompido ao fechar. Você pode tentar novamente."; }
        Paused = Items.Any(i => i.Pending);
    }
    public void Trim()
    {
        var keep = Items.Where(i => !i.Pending).OrderByDescending(i => i.Created).Take(100).Select(i => i.Id).ToHashSet();
        Items.RemoveAll(i => !i.Pending && !keep.Contains(i.Id));
    }
    public static string Key(DownloadRequest request)
    {
        var url = request.Url;
        var identity = url.AbsoluteUri;
        if (PreviewService.IsYouTube(url))
        {
            var id = url.Host == "youtu.be" ? url.AbsolutePath.Trim('/') : url.Query.TrimStart('?').Split('&')
                .FirstOrDefault(x => x.StartsWith("v=", StringComparison.Ordinal))?[2..];
            if (!string.IsNullOrEmpty(id)) identity = "youtube:" + id;
        }
        return $"{identity}\n{request.Source}\n{request.Format}\n{(request.Format == VideoFormat.Mp3 ? "audio" : request.Quality.ToString())}\n{Path.GetFullPath(request.Destination).ToUpperInvariant()}\n{request.FileName?.ToUpperInvariant()}\n{request.Clip?.Start}-{request.Clip?.End}";
    }
    public static IReadOnlyList<DownloadRequest> Batch(string text, DownloadSource source, string destination,
        VideoQuality quality, VideoFormat format, MediaPreview? preview, string? fileName = null, Clip? clip = null)
    {
        var name = OutputName.Validate(fileName);
        var links = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (links.Length is 0 or > 50) throw new ArgumentException("Cole de 1 a 50 links por vez, um por linha.");
        if (name != null && links.Length != 1) throw new ArgumentException("Para escolher um nome, cole apenas o link de um vídeo ou de uma faixa.");
        if (clip != null) Clip.ValidateInput(text, source);
        return links.Select(link =>
        {
            var origin = links.Length == 1 ? source : DownloadInput.IsSpotify(link) ? DownloadSource.Spotify : DownloadSource.Video;
            var url = DownloadInput.Validate(link, origin);
            if (name != null && origin == DownloadSource.Spotify && !url.AbsolutePath.StartsWith("/track/"))
                throw new ArgumentException("Para escolher um nome, cole o link de uma faixa do Spotify.");
            // Um trecho de vídeo sai sempre em MP4; um trecho de áudio, em MP3.
            var output = origin == DownloadSource.Spotify ? VideoFormat.Mp3 : clip != null && format != VideoFormat.Mp3 ? VideoFormat.Mp4 : format;
            return new DownloadRequest(url, destination, origin, quality, output,
                preview?.OriginalUrl == url && links.Length == 1 ? preview.MatchedUrl : null, name, clip);
        }).ToArray();
    }
}
public sealed class LibraryStore
{
    private readonly string file;
    public LibraryStore(string? directory = null) => file = Path.Combine(directory ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caeser"), "library.json");
    public DesktopLibrary Load()
    {
        if (!File.Exists(file)) return new();
        var library = JsonSerializer.Deserialize<DesktopLibrary>(File.ReadAllText(file)) ?? new();
        library.Recover(); return library;
    }
    public void Save(DesktopLibrary library)
    {
        library.Trim(); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(library)); File.Move(temporary, file, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
