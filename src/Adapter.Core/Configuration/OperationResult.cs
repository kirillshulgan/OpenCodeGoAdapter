using System.Security.Cryptography;
using System.Text.Json;

namespace OpenCodeGoAdapter.Configuration;

public enum OperationStatus { Failed, Saved, RestartRequired, InvalidProfile, InvalidCredentials, Http, Timeout, InvalidResponse }

/// <summary>Safe to display and log. Never carries credentials, response bodies or exception messages.</summary>
public readonly record struct OperationResult(OperationStatus Status, int? HttpStatus = null)
{
    public bool Succeeded => Status switch
    {
        OperationStatus.Saved or OperationStatus.RestartRequired => true,
        OperationStatus.Http => HttpStatus is >= 200 and < 300,
        _ => false
    };

    public string MessageKey => Status switch
    {
        OperationStatus.Saved => "Connection.Saved",
        OperationStatus.RestartRequired => "Profiles.Restart",
        OperationStatus.InvalidCredentials => "Connection.Invalid",
        OperationStatus.InvalidProfile => "Profiles.Invalid",
        OperationStatus.Http => "Connection.HttpStatus",
        OperationStatus.Timeout => "Connection.Timeout",
        OperationStatus.InvalidResponse => "Connection.InvalidModels",
        _ => "Connection.Failed"
    };

    internal static OperationResult Execute(Action change, OperationStatus success, OperationStatus invalid)
    {
        try
        {
            change();
            return new(success);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException or JsonException)
        {
            return new(invalid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or PlatformNotSupportedException or InvalidOperationException)
        {
            return new(OperationStatus.Failed);
        }
    }
}

public static class ConnectionCheck
{
    // The host supplies a configured client. Only the HTTP status crosses the UI boundary.
    public static async Task<OperationResult> CheckModelsAsync(HttpClient client, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.GetAsync("models", HttpCompletionOption.ResponseHeadersRead, limit.Token);
            return new(OperationStatus.Http, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(OperationStatus.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            return new(OperationStatus.Failed);
        }
    }
}
