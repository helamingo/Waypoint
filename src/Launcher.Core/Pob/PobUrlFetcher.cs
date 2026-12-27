using Launcher.Core;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

/// <summary>
/// Fetcher for supported Path of Building sharing URLs.
/// Invoked automatically by the UI when the user previews a URL; offline share codes and XML files make zero network calls.
/// </summary>
public static class PobUrlFetcher
{
    static readonly HttpClient Client = CreateClient();

    static HttpClient CreateClient()
    {
        // Redirects are followed manually below so every hop is re-checked against the supported-host allowlist.
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Waypoint-PoB-Importer/1.0");
        return client;
    }

    /// <summary>Returns true when <paramref name="input"/> looks like an HTTP(S) URL.</summary>
    public static bool IsUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim();
        return Uri.TryCreate(s, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns true when <paramref name="input"/> is a supported HTTPS PoB sharing URL.</summary>
    public static bool IsSupportedUrl(string? input) =>
        !string.IsNullOrWhiteSpace(input) && TryResolveRawUrl(input.Trim(), out _, out _);

    /// <summary>
    /// Downloads a PoB share code from a supported sharing URL
    /// (<c>pobb.in</c>, <c>poe.ninja</c>, <c>maxroll.gg</c>, <c>pob.codes</c>, <c>pastebin.com</c>, <c>poedb.tw</c>).
    /// </summary>
    public static Task<string> FetchAsync(string url, CancellationToken ct = default) =>
        FetchAsync(url, Client, ct);

    internal static async Task<string> FetchAsync(string url, HttpClient client, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!TryResolveRawUrl(url.Trim(), out Uri? rawUri, out string? error))
            throw new InvalidOperationException(error ?? L.Text("Unsupported PoB sharing URL."));

        Uri current = rawUri!;
        HttpResponseMessage? response = null;
        for (int redirects = 0; ; redirects++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (IsOfflineError(ex))
            {
                throw new InvalidOperationException(
                    L.Text("No internet connection (could not reach {0}). You can still import offline by pasting a PoB share code or loading an XML file.", current.Host), ex);
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException(
                    L.Text("Could not download build from {0}: {1}. You can still import offline by pasting a PoB share code or loading an XML file.", current.Host, ex.Message), ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    L.Text("Timed out reaching {0}. Check your internet connection, or import offline by pasting a PoB share code or loading an XML file.", current.Host), ex);
            }

            if (!IsRedirect(response.StatusCode)) break;
            Uri? location = response.Headers.Location;
            if (location is null)
            {
                response.Dispose();
                throw new InvalidOperationException(L.Text("Failed to fetch PoB code from {0} (HTTP {1}).", current.Host, (int)response.StatusCode));
            }
            if (redirects >= MaxRedirects)
            {
                response.Dispose();
                throw new InvalidOperationException(L.Text("Too many redirects while fetching PoB code from {0}.", rawUri!.Host));
            }
            Uri target = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (!IsAllowedRedirect(target, out string? redirectError))
            {
                response.Dispose();
                throw new InvalidOperationException(L.Text("The URL on {0} redirected to an unsupported address: {1}", rawUri!.Host, redirectError));
            }
            response.Dispose();
            current = target;
        }

        using (response!)
        {
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(L.Text("Failed to fetch PoB code from {0} (HTTP {1}).", rawUri!.Host, (int)response.StatusCode));

            if (response.Content.Headers.ContentLength is long declared && declared > PobParser.MaximumCodeCharacters)
                throw new InvalidDataException(L.Text("The fetched PoB code exceeds the 2 MiB size limit."));

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + read > PobParser.MaximumCodeCharacters)
                    throw new InvalidDataException(L.Text("The fetched PoB code exceeds the 2 MiB size limit."));
                memory.Write(buffer, 0, read);
            }

            string text = Encoding.UTF8.GetString(memory.ToArray()).Trim();
            if (text.Length == 0)
                throw new InvalidDataException(L.Text("The response from {0} was empty.", rawUri!.Host));
            if (text.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.Text("The URL on {0} returned a web page instead of a raw PoB export code.", rawUri!.Host));
            return text;
        }
    }

    const int MaxRedirects = 5;

    static bool IsRedirect(System.Net.HttpStatusCode status) =>
        status is System.Net.HttpStatusCode.MovedPermanently or System.Net.HttpStatusCode.Found or System.Net.HttpStatusCode.SeeOther
            or System.Net.HttpStatusCode.TemporaryRedirect or System.Net.HttpStatusCode.PermanentRedirect;

    /// <summary>A redirect hop must stay on HTTPS and on one of the supported PoB hosts.</summary>
    static bool IsAllowedRedirect(Uri target, out string? error)
    {
        error = null;
        if (!string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = L.Text("only HTTPS URLs are allowed");
            return false;
        }
        if (target.UserInfo.Length > 0)
        {
            error = L.Text("credentials in URLs are not allowed");
            return false;
        }
        if (!target.IsDefaultPort)
        {
            error = L.Text("only the default HTTPS port is allowed");
            return false;
        }
        string host = target.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host is "pobb.in" or "pastebin.com" or "poe.ninja" or "maxroll.gg" or "pob.codes" or "api.pob.codes" or "poedb.tw") return true;
        error = L.Text("unsupported host '{0}'", host);
        return false;
    }

    static bool IsOfflineError(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
        || ex.InnerException is SocketException;

    internal static bool TryResolveRawUrl(string url, out Uri? rawUri, out string? error)
    {
        rawUri = null;
        error = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            error = L.Text("The provided value is not a valid absolute URL.");
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = L.Text("Only HTTPS URLs are supported for explicit PoB fetching.");
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];

        string path = uri.AbsolutePath.Trim('/');
        if (path.Length == 0)
        {
            error = L.Text("The URL on {0} does not contain a build identifier.", host);
            return false;
        }

        switch (host)
        {
            case "pobb.in":
            {
                string id = path;
                if (id.StartsWith("pob/", StringComparison.OrdinalIgnoreCase)) id = id[4..];
                if (id.EndsWith("/raw", StringComparison.OrdinalIgnoreCase)) id = id[..^4];
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]+$"))
                {
                    error = L.Text("Invalid pobb.in build URL.");
                    return false;
                }
                rawUri = new Uri($"https://pobb.in/pob/{id}");
                return true;
            }
            case "pastebin.com":
            {
                string id = path.StartsWith("raw/", StringComparison.OrdinalIgnoreCase) ? path[4..] : path;
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9]+$"))
                {
                    error = L.Text("Invalid pastebin.com URL.");
                    return false;
                }
                rawUri = new Uri($"https://pastebin.com/raw/{id}");
                return true;
            }
            case "poe.ninja":
            {
                var m = Regex.Match(path, @"^(?:poe1/)?pob/(?:raw/)?([A-Za-z0-9_-]+)(?:/raw)?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    rawUri = new Uri($"https://poe.ninja/poe1/pob/raw/{m.Groups[1].Value}");
                    return true;
                }
                if (path.Contains("/profile/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("profile/", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("/character/", StringComparison.OrdinalIgnoreCase))
                {
                    error = L.Text("poe.ninja character profile pages do not allow direct automated export. Open the character page in your browser, click 'Copy PoB code' (or 'Open in PoB'), and paste the share code or poe.ninja/poe1/pob/<id> link here.");
                    return false;
                }
                error = L.Text("Unsupported poe.ninja URL format. Use a poe.ninja/poe1/pob/<id> link or paste the PoB export code directly.");
                return false;
            }
            case "maxroll.gg":
            {
                var m = Regex.Match(path, @"^poe/pob/([A-Za-z0-9_-]+)$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    rawUri = new Uri($"https://maxroll.gg/poe/api/pob/{m.Groups[1].Value}");
                    return true;
                }
                var mApi = Regex.Match(path, @"^poe/api/pob/([A-Za-z0-9_-]+)$", RegexOptions.IgnoreCase);
                if (mApi.Success)
                {
                    rawUri = new Uri($"https://maxroll.gg/poe/api/pob/{mApi.Groups[1].Value}");
                    return true;
                }
                error = L.Text("Unsupported maxroll.gg URL format. Use a maxroll.gg/poe/pob/<id> link.");
                return false;
            }
            case "pob.codes":
            {
                string id = path;
                if (id.StartsWith("b/", StringComparison.OrdinalIgnoreCase)) id = id[2..];
                if (id.StartsWith("raw/", StringComparison.OrdinalIgnoreCase)) id = id[4..];
                if (id.EndsWith("/raw", StringComparison.OrdinalIgnoreCase)) id = id[..^4];
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]+$"))
                {
                    error = L.Text("Invalid pob.codes URL.");
                    return false;
                }
                rawUri = new Uri($"https://api.pob.codes/{id}/raw");
                return true;
            }
            case "poedb.tw":
            {
                var m = Regex.Match(path, @"^(?:[a-z]{2}/)?pob/([A-Za-z0-9_-]+)(?:/raw)?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    rawUri = new Uri($"https://poedb.tw/pob/{m.Groups[1].Value}/raw");
                    return true;
                }
                error = L.Text("Unsupported poedb.tw URL format. Use a poedb.tw/pob/<id> link.");
                return false;
            }
            default:
                error = L.Text("Unsupported PoB host '{0}'. Supported hosts: pobb.in, poe.ninja, maxroll.gg, pob.codes, pastebin.com, poedb.tw.", host);
                return false;
        }
    }
}
