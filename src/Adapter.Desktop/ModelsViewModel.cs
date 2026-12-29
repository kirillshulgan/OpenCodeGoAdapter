using CommunityToolkit.Mvvm.ComponentModel;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;

namespace Adapter.Desktop;

internal sealed partial class ModelsViewModel(LocalizationService language, ProfileItem[] choices,
    ProfileItem initial, Func<string, CancellationToken, Task<ModelListResult>> load) : ObservableObject
{
    private CancellationTokenSource? _current;
    public ProfileItem[] Choices => choices;
    public string this[string key] => language["Desktop." + key];
    public string ActionText => Loading ? language["Common.Cancel"] : this["ModelsCheck"];
    public string RouteLabel => language["Route." + Selected.Route];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RouteLabel))] private ProfileItem selected = initial;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActionText))] private bool loading;
    [ObservableProperty] private string notice = language["Desktop.ModelsPrompt"];
    [ObservableProperty] private string error = "";
    [ObservableProperty] private IReadOnlyList<string> ids = [];

    partial void OnSelectedChanged(ProfileItem value)
    {
        Cancel();
        Ids = [];
        Error = "";
        Notice = this["ModelsPrompt"];
    }

    internal void Cancel()
    {
        var previous = _current;
        _current = null;
        previous?.Cancel();
        Loading = false;
    }

    internal async Task CheckAsync()
    {
        if (Loading)
        {
            Cancel();
            Notice = this["ModelsCancelled"];
            return;
        }
        var id = Selected.Identity;
        using var request = new CancellationTokenSource();
        _current = request;
        Loading = true;
        Ids = [];
        Error = "";
        Notice = language["Connection.ModelsLoading"];
        try
        {
            var result = await Task.Run(() => load(id, request.Token), request.Token);
            // A provider can finish after cancellation, even after switching back to this profile.
            if (_current != request) return;
            if (!result.Result.Succeeded)
            {
                Notice = "";
                Error = DescribeError(result.Result);
                return;
            }
            Ids = result.Ids;
            Notice = Ids.Count == 0 ? this["ModelsEmpty"] :
                language.Format(result.Truncated ? "Desktop.ModelsLimit" : "Connection.ModelsCount", Ids.Count);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_current == request)
            {
                _current = null;
                Loading = false;
            }
        }
    }

    private string DescribeError(OperationResult result) => result.HttpStatus switch
    {
        429 or 502 or 503 or 504 when Selected.Route == RouteMode.AdapterHost =>
            language.Format("Connection.ModelsHostError", result.HttpStatus),
        401 or 403 or 429 => this["Models" + result.HttpStatus],
        504 => language["Connection.Timeout"],
        int code => language.Format(result.MessageKey, code),
        _ when result.Status is OperationStatus.Timeout or OperationStatus.InvalidResponse => language[result.MessageKey],
        _ => this["ModelsFailed"]
    };
}
