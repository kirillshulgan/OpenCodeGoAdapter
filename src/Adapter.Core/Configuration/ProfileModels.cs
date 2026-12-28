using System.Text.Json;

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

    public static async Task<ModelListResult> LoadAsync(AdapterProfile profile, CancellationToken token)
    {
        var address = profile.Address;
        if (!profile.Settings.Enabled ||
            !OpenCodeAdapterOptions.IsValidListenUrl(address.GetLeftPart(UriPartial.Authority)))
            return new(new(OperationStatus.InvalidProfile), []);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var endpoint = new Uri(address.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/models");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new("Bearer", profile.LocalKey);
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
                    id.Contains(profile.LocalKey, StringComparison.Ordinal) ||
                    profile.Keys.Any(k => id.Contains(k.Secret, StringComparison.Ordinal)) || !seen.Add(id)) continue;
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
