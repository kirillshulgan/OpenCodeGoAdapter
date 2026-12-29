using System.Security.Cryptography;
using System.Text.Json;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Configuration;

public enum OperationStatus { Failed, Saved, RestartRequired, InvalidProfile, InvalidCredentials, Http, Timeout, InvalidResponse, HostUnavailable }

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
        OperationStatus.HostUnavailable => "Connection.HostCheckUnavailable",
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
    // Use the saved pair, never a draft or a shared Authorization header.
    public static async Task<OperationResult> CheckModelsAsync(RouteMode route, CredentialService credentials,
        IProviderChecks checks, CancellationToken token)
    {
        if (route is not (RouteMode.Direct or RouteMode.AdapterHost)) return new(OperationStatus.InvalidProfile);
        if (!credentials.TryGetPair(out _, out var key)) return new(OperationStatus.InvalidCredentials);
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var read = checks.Capture(route, HostOperation.Models);
            if (read == null) return new(OperationStatus.HostUnavailable);
            using var response = await read(key, limit.Token);
            limit.Token.ThrowIfCancellationRequested();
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
