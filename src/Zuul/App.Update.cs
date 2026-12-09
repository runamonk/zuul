using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Threading;

namespace Zuul;

public partial class App
{
    internal static readonly string AppVersion =
        (typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev").Split('+')[0];
    private const string Repo = "runamonk/zuul";
    private const string UpdaterName = "ZuulUpdater.exe";
    private static readonly string UpdateFolder = Path.Combine(Path.GetTempPath(), "Zuul-update");
    private string? _updateZip;
    private bool _checkingForUpdates;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    private void InitializeUpdates()
    {
        // Left over from the last update. The updater may still be exiting, so this is best effort.
        try { if (Directory.Exists(UpdateFolder)) Directory.Delete(UpdateFolder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // It lives in the tray for weeks, so it looks at the clock every 10 minutes; GitHub is only asked
        // once EveryHours have passed since the last time.
        _updateTimer.Tick += async (_, _) => await AutoUpdate();
        _updateTimer.Start();
        // Starting with Windows, the network may not be up yet.
        DispatcherTimer.RunOnce(async () => await AutoUpdate(), TimeSpan.FromSeconds(30));
        // The first start after an update says so.
        var updates = _settings.Updates ?? new();
        if (Version.TryParse(updates.LastVersion, out var last) && Version.TryParse(AppVersion, out var now) && now > last)
            DispatcherTimer.RunOnce(() => Tell($"Now on version {AppVersion}.", "Updated Zuul"), TimeSpan.FromSeconds(2));
        if (updates.LastVersion != AppVersion) SaveUpdates(updates with { LastVersion = AppVersion });
    }

    private async void CheckForUpdates_Click()
    {
        try { await CheckForUpdates(); }
        catch (Exception e) { Tell(e.Message); }
    }

    // Quiet: nobody asked, so it only speaks up just before restarting. Dev builds never check.
    private async Task AutoUpdate()
    {
        var updates = _settings.Updates ?? new();
        if (!updates.Automatic || !Version.TryParse(AppVersion, out _)) return;
        var every = TimeSpan.FromHours(Math.Max(1, updates.EveryHours));
        if (updates.LastCheckUtc is { } last && DateTime.UtcNow - last < every && last <= DateTime.UtcNow) return;
        try { await CheckForUpdates(quiet: true); }
        catch (Exception e) { Trace.TraceWarning("Automatic update failed: " + e.Message); }
    }

    // Someone's typing in the launcher or changing settings.
    private bool InUse => _launcher?.IsVisible == true || _settingsDialog != null;

    private async Task CheckForUpdates(bool quiet = false)
    {
        if (!Version.TryParse(AppVersion, out var current))
        {
            Tell($"This is a development build ({AppVersion}), so it doesn't update itself.");
            return;
        }
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        if (!quiet) Toast.ShowMessage("Checking for updates…");
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Zuul/" + AppVersion);
            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var release = await LatestRelease(http, check.Token);
            SaveUpdates((_settings.Updates ?? new()) with { LastCheckUtc = DateTime.UtcNow });
            var tag = release.Tag;
            if (!Version.TryParse(tag.TrimStart('v'), out var latest))
                throw new IOException($"The latest release has an unexpected version ({tag}).");
            if (latest <= current)
            {
                if (!quiet) Tell($"You're on the latest version ({AppVersion}).");
                return;
            }
            var updater = Path.Combine(AppContext.BaseDirectory, UpdaterName);
            if (!File.Exists(updater))
                throw new IOException($"{UpdaterName} is missing, so this copy can't update itself. Download version {latest} from GitHub instead.");
            Directory.CreateDirectory(UpdateFolder);
            var zip = Path.Combine(UpdateFolder, $"Zuul-{latest}.zip");
            await Download(http, release.Zip, zip, release.Sha256, latest, quiet);
            // The updater runs from temp so nothing in the app folder is in use while it installs.
            File.Copy(updater, Path.Combine(UpdateFolder, UpdaterName), true);
            // Set now, so quitting while it waits installs it too.
            _updateZip = zip;
            _toast?.Dismiss();
            // Not out from under someone mid-search. Checked again after the toast, in case they started one meanwhile.
            do
            {
                while (InUse) await Task.Delay(TimeSpan.FromSeconds(5));
                Toast.ShowMessage($"Installing version {latest}, back in a moment…", heading: "Updating Zuul");
                await Task.Delay(TimeSpan.FromSeconds(3));
            } while (InUse);
            Quit();
        }
        catch (OperationCanceledException) { throw new IOException("GitHub didn't answer in time. Try again later."); }
        finally { _checkingForUpdates = false; }
    }

    private void SaveUpdates(UpdateSettings updates)
    {
        _settings = _settings with { Updates = updates };
        try { _settings.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning("Could not save the update settings: " + e.Message); }
    }

    // Progress shows in the toast; without a size from GitHub there's no bar, just the line.
    // The newest release: its tag, the Windows zip's address and the zip's sha256. github.com is asked
    // first, because the API allows only 60 requests an hour per address, shared with every other app
    // there. Releases list their checksums in SHA256SUMS; older ones without it go through the API.
    private static async Task<(string Tag, string Zip, string Sha256)> LatestRelease(HttpClient http, CancellationToken token)
    {
        try
        {
            // Redirects to .../releases/tag/v1.2.3.
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{Repo}/releases/latest"), token);
            head.EnsureSuccessStatusCode();
            var tag = Uri.UnescapeDataString(head.RequestMessage!.RequestUri!.Segments[^1]);
            var download = $"https://github.com/{Repo}/releases/download/{tag}/";
            foreach (var line in (await http.GetStringAsync(download + "SHA256SUMS", token)).Split('\n'))
                if (line.Split(' ', 2, StringSplitOptions.TrimEntries) is [{ Length: 64 } sha256, var name] &&
                    name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                    return (tag, download + name.TrimStart('*'), sha256);
        }
        catch (HttpRequestException) { }

        if (DateTime.UtcNow < _apiLimitedUntil) throw ApiLimited();
        using var response = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", token);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
            response.StatusCode == System.Net.HttpStatusCode.Forbidden && response.Headers.TryGetValues("X-RateLimit-Remaining", out var left) && left.FirstOrDefault() == "0")
        {
            _apiLimitedUntil = response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) && long.TryParse(reset.FirstOrDefault(), out var at)
                ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime
                : DateTime.UtcNow + (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromHours(1));
            throw ApiLimited();
        }
        response.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var latest = release.RootElement.GetProperty("tag_name").GetString() ?? "";
        var asset = release.RootElement.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("name").GetString()?.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase) == true);
        if (asset.ValueKind == JsonValueKind.Undefined) throw new IOException($"Release {latest} has no Windows download.");
        var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
        if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal))
            throw new IOException($"Release {latest} has no checksum, so it can't be verified.");
        return (latest, asset.GetProperty("browser_download_url").GetString()!, digest["sha256:".Length..]);
    }

    // GitHub asked to wait; until then the API isn't asked at all.
    private static DateTime _apiLimitedUntil;
    private static IOException ApiLimited() =>
        new($"No update check this time; GitHub asked to wait until {_apiLimitedUntil.ToLocalTime():t}. Nothing's wrong.");

    // Progress shows only when someone asked for the update.
    private async Task Download(HttpClient http, string url, string zip, string sha256, Version version, bool quiet)
    {
        if (!quiet) Toast.ShowMessage($"Downloading Zuul {version}…");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = File.Create(zip))
            {
                var buffer = new byte[81920];
                long received = 0;
                var shown = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    hash.AppendData(buffer, 0, read);
                    received += read;
                    if (quiet || total <= 0) continue;
                    var percent = (int)(received * 100 / total);
                    if (percent == shown) continue;
                    shown = percent;
                    Toast.ShowMessage($"Downloading Zuul {version}… {percent}%", percent);
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The download didn't match its checksum, so it was thrown away. Try again later.");
        }
        catch
        {
            try { File.Delete(zip); } catch (IOException) { }
            throw;
        }
    }

    // Called by Quit, once nothing else needs the app folder.
    private void StartUpdater()
    {
        if (_updateZip == null) return;
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(UpdateFolder, UpdaterName))
            {
                ArgumentList = { "--pid", Environment.ProcessId.ToString(), "--zip", _updateZip,
                    "--app", Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), "--from", AppVersion }
            });
        }
        catch (Exception e) { Trace.TraceWarning("Could not start the updater: " + e.Message); }
    }

    // Update news goes in a toast, not the launcher, which would vanish the moment anything else got focus.
    private ToastWindow? _toast;
    private ToastWindow Toast => _toast ??= new ToastWindow();

    private void Tell(string text, string? heading = null) => Toast.ShowMessage(text, hideAfter: TimeSpan.FromSeconds(6), heading: heading);
}
