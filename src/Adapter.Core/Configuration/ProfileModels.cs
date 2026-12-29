using System.Text.Json;
using OpenCodeGoAdapter.Credentials;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>Only model identifiers and a safe status leave the connection check.</summary>
public sealed record ModelListResult(OperationResult Result, IReadOnlyList<string> Ids, bool Truncated = false);

public static class ProfileModels
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxIds = 100;
    // Exercise the actual listener, route, key selection and cooldowns. Never forward a local key.
    private static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });

    public static Task<ModelListResult> LoadAsync(AdapterProfile profile, CancellationToken token)
    {
        if (!profile.Settings.Enabled || profile.Settings.RouteMode is not (RouteMode.Direct or RouteMode.AdapterHost))
            return Task.FromResult(new ModelListResult(new(OperationStatus.InvalidProfile), []));
        return ReadAsync(profile.Address, profile.LocalKey,
            id => profile.Keys.Any(k => id.Contains(k.Secret, StringComparison.Ordinal)), token);
    }

    public static Task<ModelListResult> LoadPrimaryAsync(OpenCodeAdapterOptions options, CredentialService credentials,
        CancellationToken token)
    {
        if (options.Profiles.Length != 0 || !OpenCodeAdapterOptions.IsValidListenUrl(options.ListenUrl))
            return Task.FromResult(new ModelListResult(new(OperationStatus.InvalidProfile), []));
        if (!credentials.TryGetPair(out var local, out var provider))
            return Task.FromResult(new ModelListResult(new(OperationStatus.InvalidCredentials), []));
        return ReadAsync(new Uri(options.ApiBaseUrl), local, id => id.Contains(provider, StringComparison.Ordinal), token);
    }

    private static async Task<ModelListResult> ReadAsync(Uri address, string localKey, Func<string, bool> sensitive,
        CancellationToken token)
    {
        if (!OpenCodeAdapterOptions.IsValidListenUrl(address.GetLeftPart(UriPartial.Authority)))
            return new(new(OperationStatus.InvalidProfile), []);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var endpoint = new Uri(address.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/models");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new("Bearer", localKey);
            using var response = await Local.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = new OperationResult(OperationStatus.Http, (int)response.StatusCode);
            if (!status.Succeeded) return new(status, []);
            if (response.Content.Headers.ContentLength > MaxBytes) return Invalid();
            await response.Content.LoadIntoBufferAsync(MaxBytes, deadline.Token);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return Invalid();

            var ids = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in data.EnumerateArray())
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var field) ||
                    field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: > 0 and <= 256 } id ||
                    id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) ==
                        System.Globalization.UnicodeCategory.Format) ||
                    id.Contains(localKey, StringComparison.Ordinal) || sensitive(id) ||
                    HostConnection.ContainsTokenPattern(id) || !seen.Add(id)) continue;
                if (ids.Count == MaxIds) return new(status, ids, true);
                ids.Add(id);
            }
            return ids.Count == 0 && data.GetArrayLength() != 0 ? Invalid() : new(status, ids);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(new(OperationStatus.Timeout), []);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException ||
            ex is HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded })
        {
            return Invalid();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException)
        {
            return new(new(OperationStatus.Failed), []);
        }
    }

    private static ModelListResult Invalid() => new(new(OperationStatus.InvalidResponse), []);
}
