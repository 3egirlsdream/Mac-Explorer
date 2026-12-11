using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views.Dialogs;

public partial class SettingsDialog : DialogWindow
{
    internal SettingsView View { get; }

    internal Task FolderCoverPreviewsReady => View.FolderCoverPreviewsReady;

    public SettingsDialog()
        : this(
            App.Services.GetRequiredService<IDefaultAppService>(),
            App.Services.GetRequiredService<ISettingsService>(),
            App.Services.GetRequiredService<IThemeService>(),
            App.Services.GetRequiredService<ITypographyService>(),
            App.Services.GetRequiredService<IOpenWithAppService>(),
            App.Services.GetRequiredService<IAppUpdateService>(),
            App.Services.GetRequiredService<IInteractionStyleService>(),
            App.Services.GetRequiredService<IGlobalSearchScopeService>(),
            App.Services.GetRequiredService<ILocalSendService>(),
            App.Services.GetRequiredService<ILocalizationService>(),
            pinnedFolderService: App.Services.GetRequiredService<IPinnedFolderService>())
    {
    }

    internal SettingsDialog(
        IDefaultAppService defaultAppService,
        ISettingsService settingsService,
        IThemeService themeService,
        ITypographyService typographyService,
        IOpenWithAppService openWithService,
        IAppUpdateService appUpdateService,
        IInteractionStyleService? interactionStyleService = null,
        IGlobalSearchScopeService? globalSearchScopeService = null,
        ILocalSendService? localSendService = null,
        ILocalizationService? localizationService = null,
        ILauncher? launcher = null,
        IPinnedFolderService? pinnedFolderService = null,
        Func<Task<string?>>? checkGitAvailability = null)
    {
        InitializeComponent();
        View = new SettingsView(
            defaultAppService,
            settingsService,
            themeService,
            typographyService,
            openWithService,
            appUpdateService,
            interactionStyleService,
            globalSearchScopeService,
            localSendService,
            localizationService,
            launcher,
            pinnedFolderService,
            checkGitAvailability);
        View.UseDialogLayout(true);
        SettingsContentHost.Content = View;

        AddHandler(WindowOpenedEvent, (_, _) => View.PrepareForDisplay());
        Opened += (_, _) => View.PrepareForDisplay();
        Closed += (_, _) => View.Dispose();
    }

    internal T? FindControl<T>(string name) where T : Control => View.FindControl<T>(name);

    internal void ShowAbout() => View.ShowAbout();

    internal void ShowAvailableUpdate(VersionInfo version) => View.ShowAvailableUpdate(version);
}
