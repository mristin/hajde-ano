using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HajdeAno.Core;

namespace HajdeAno.App.ViewModels;

public sealed partial class CategoryToggleViewModel(Category category, bool enabled) : ViewModelBase
{
    public Category Category { get; } = category;

    public string Name => Category.DisplayName() + (Category.IsIndirect() ? " (strict mode)" : "");

    [ObservableProperty]
    private bool _enabled = enabled;
}

/// <summary>Screen 5: settings.</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly WorkspaceViewModel _workspace;

    public SettingsViewModel(WorkspaceViewModel workspace)
    {
        _workspace = workspace;
        var s = workspace.Services.Settings;
        _threads = s.Threads;
        _strictMode = s.StrictMode;
        _secondPass = s.SecondPass;
        foreach (var c in Categories.All)
        {
            CategoryToggles.Add(new CategoryToggleViewModel(c, !s.DisabledCategories.Contains(c)));
        }
    }

    public ObservableCollection<CategoryToggleViewModel> CategoryToggles { get; } = [];

    [ObservableProperty]
    private int _threads;

    [ObservableProperty]
    private bool _strictMode;

    [ObservableProperty]
    private bool _secondPass;

    /// <summary>Which model is used.</summary>
    public string ModelStatus => Services.ModelService.Describe();

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _isBusy;

    public string DataDirectory => _workspace.Services.DataDirectory;

    public string SessionDirectory => _workspace.Services.Session?.Directory ?? "";

    [RelayCommand]
    private void Save()
    {
        var s = _workspace.Services.Settings;
        s.Threads = Math.Max(0, Threads);
        s.StrictMode = StrictMode;
        s.SecondPass = SecondPass;
        s.DisabledCategories = CategoryToggles
            .Where(t => !t.Enabled)
            .Select(t => t.Category)
            .ToList();
        _workspace.Services.SaveSettings();
        _workspace.Input.RefreshModelInfo();
        Message = "Settings saved.";
    }

    [RelayCommand]
    private async Task TestModelAsync()
    {
        Save();
        IsBusy = true;
        Message = "Loading the model…";
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await _workspace.Services.Models.GetAsync(
                _workspace.Services.Settings,
                CancellationToken.None
            );
            Message = $"Model loaded in {sw.Elapsed.TotalSeconds:F1} s.";
        }
        catch (FileNotFoundException e)
        {
            Message = e.Message;
        }
        catch (Exception e)
            when (e
                    is InvalidOperationException
                        or IOException
                        or Microsoft.ML.OnnxRuntime.OnnxRuntimeException
            )
        {
            Message = $"Could not load the model ({e.GetType().Name}).";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
