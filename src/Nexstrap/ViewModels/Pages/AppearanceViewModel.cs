using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Nexstrap.Core;
using Nexstrap.Models;
using Nexstrap.Services.Appearance;
using Nexstrap.Services.Configuration;
using Nexstrap.Services.Dialogs;
using Nexstrap.Services.Roblox;

namespace Nexstrap.ViewModels.Pages;

/// <summary>A value plus its human label, for combo boxes.</summary>
/// <summary>A dropdown entry. A label given as a function follows the app language.</summary>
public sealed class Choice<T> : ObservableObject
{
    private readonly Func<string> _label;

    public Choice(T value, string label)
    {
        Value = value;
        _label = () => label;
    }

    public Choice(T value, Func<string> label)
    {
        Value = value;
        _label = label;
        Loc.Changed += (_, _) => OnPropertyChanged(nameof(Label));
    }

    public T Value { get; }

    public string Label => _label();
}

/// <summary>One page in the sidebar editor.</summary>
public sealed class SidebarRow(string title, bool shown, Action<SidebarRow, bool> onShownChanged)
{
    public string Title { get; } = title;

    public string Label => Loc.GetOr("Nav." + Title.Replace(" ", ""), Title);

    public bool CanHide => SidebarLayout.CanHide(Title);

    public bool Shown
    {
        get => shown;
        set
        {
            shown = value;
            onShownChanged(this, value);
        }
    }
}

public sealed partial class AppearanceViewModel : PageViewModel
{
    private const string ThemeFileFilter = "Nexstrap theme (*.json)|*.json";

    private readonly ISettingsService _settings;
    private readonly IRobloxFontService _robloxFont;
    private readonly IRobloxModService _mods;
    private readonly IRobloxClientService _client;
    private readonly IAppearanceService _appearance;
    private readonly IThemeService _theme;
    private readonly IFontCatalog _fonts;
    private readonly IDialogService _dialogs;
    private readonly IFileDialogService _files;
    private readonly ILogger<AppearanceViewModel> _logger;
    private bool _syncing;
    private bool _fontsRequested;

    public AppearanceViewModel(IAppearanceService appearance, IThemeService theme, IFontCatalog fonts,
        IDialogService dialogs, IFileDialogService files, ISettingsService settings, IRobloxFontService robloxFont,
        IRobloxModService mods, IRobloxClientService client, ILogger<AppearanceViewModel> logger)
    {
        _settings = settings;
        _robloxFont = robloxFont;
        _mods = mods;
        _client = client;
        client.StateChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(RobloxFontStatus));
            OnPropertyChanged(nameof(ModsWontApply));
        });
        _appearance = appearance;
        _theme = theme;
        _fonts = fonts;
        _dialogs = dialogs;
        _files = files;
        _logger = logger;

        FontsView = CollectionViewSource.GetDefaultView(_fontList);
        FontsView.Filter = o => string.IsNullOrWhiteSpace(FontSearch)
                                || ((FontOption)o).Name.Contains(FontSearch.Trim(), StringComparison.OrdinalIgnoreCase);

        _accentHex = appearance.Current.AccentColor;
        appearance.Changed += (_, _) => SyncFromSettings();
        RefreshSavedProfiles();
        LoadSidebarRows();
        Loc.Changed += (_, _) => LoadSidebarRows();
    }

    public override string Title => Loc.Get("Nav.Appearance");

    public override string Subtitle => Loc.Get("Page.Appearance");

    private AppearanceSettings Current => _appearance.Current;

    // ===== Theme =====

    public bool IsDark
    {
        get => Current.Theme == AppTheme.Dark;
        set { if (value) _appearance.SetTheme(AppTheme.Dark); }
    }

    public bool IsLight
    {
        get => Current.Theme == AppTheme.Light;
        set { if (value) _appearance.SetTheme(AppTheme.Light); }
    }

    // ===== Accent =====

    public IReadOnlyList<string> AccentSwatches { get; } =
        ["#7C6CFF", "#6366F1", "#38BDF8", "#22D3EE", "#14B8A6", "#22C55E", "#EAB308", "#F97316", "#F43F5E", "#EC4899"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccentPreview))]
    private string _accentHex;

    [ObservableProperty]
    private string? _accentError;

    public Brush AccentPreview => ColorUtil.TryParseHex(AccentHex, out var c)
        ? new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B))
        : Brushes.Transparent;

    partial void OnAccentHexChanged(string value)
    {
        if (_syncing) return;
        if (_appearance.SetAccent(value))
            AccentError = null;
        else
            AccentError = string.IsNullOrWhiteSpace(value) ? Loc.Get("Appearance.EnterAColourLike7C6CFF") : Loc.Get("Appearance.UseRGBOrRRGGBBEG");
    }

    [RelayCommand]
    private void PickSwatch(string hex) => AccentHex = hex;

    // ===== Font =====

    private readonly ObservableCollection<FontOption> _fontList = [];

    public ICollectionView FontsView { get; }

    [ObservableProperty]
    private bool _isLoadingFonts;

    [ObservableProperty]
    private string _fontSearch = "";

    partial void OnFontSearchChanged(string value) => FontsView.Refresh();

    public string CurrentFontName => Current.FontFamily;

    [ObservableProperty]
    private string _previewText = Loc.Get("Appearance.TheQuickBrownFoxJumpsOver");

    private FontOption? _selectedFont;

    public FontOption? SelectedFont
    {
        get => _selectedFont;
        set
        {
            if (!SetProperty(ref _selectedFont, value) || value is null || _syncing) return;
            if (!string.Equals(value.Name, Current.FontFamily, StringComparison.OrdinalIgnoreCase))
                _appearance.SetFont(value.Name);
        }
    }

    [RelayCommand]
    private void ResetFont() => _appearance.SetFont(AppearanceSettings.DefaultFont);

    private async Task LoadFontsAsync()
    {
        IsLoadingFonts = true;
        try
        {
            var fonts = await _fonts.GetFontsAsync();
            _fontList.Clear();
            foreach (var f in fonts) _fontList.Add(f);
            SyncSelectedFont();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Font list failed to load");
        }
        finally
        {
            IsLoadingFonts = false;
        }
    }

    private void SyncSelectedFont()
    {
        _syncing = true;
        SelectedFont = _fontList.FirstOrDefault(f => string.Equals(f.Name, Current.FontFamily, StringComparison.OrdinalIgnoreCase));
        _syncing = false;
    }

    // ===== Design =====

    public IReadOnlyList<Choice<CornerStyle>> CornerChoices { get; } =
    [
        new(CornerStyle.Normal, () => Loc.Get("Appearance.Corners.Normal")),
        new(CornerStyle.Sharp, () => Loc.Get("Appearance.Corners.Sharp")),
        new(CornerStyle.Round, () => Loc.Get("Appearance.Corners.Round"))
    ];

    public IReadOnlyList<Choice<CardStyle>> CardChoices { get; } =
    [
        new(CardStyle.Solid, () => Loc.Get("Appearance.Cards.Solid")),
        new(CardStyle.Glass, () => Loc.Get("Appearance.Cards.Glass")),
        new(CardStyle.Outline, () => Loc.Get("Appearance.Cards.Outline"))
    ];

    public IReadOnlyList<Choice<SidebarTone>> SidebarToneChoices { get; } =
    [
        new(SidebarTone.Default, () => Loc.Get("Appearance.SidebarTone.Default")),
        new(SidebarTone.Accent, () => Loc.Get("Appearance.SidebarTone.Accent")),
        new(SidebarTone.Clear, () => Loc.Get("Appearance.SidebarTone.Clear"))
    ];

    public IReadOnlyList<Choice<PageTransition>> TransitionChoices { get; } =
    [
        new(PageTransition.Slide, () => Loc.Get("Appearance.Transition.Slide")),
        new(PageTransition.Fade, () => Loc.Get("Appearance.Transition.Fade")),
        new(PageTransition.None, () => Loc.Get("Appearance.Transition.None"))
    ];

    public CornerStyle Corners
    {
        get => Current.Corners;
        set { if (!_syncing && value != Current.Corners) _appearance.ChangeDesign(a => a.Corners = value); }
    }

    public CardStyle Cards
    {
        get => Current.Cards;
        set { if (!_syncing && value != Current.Cards) _appearance.ChangeDesign(a => a.Cards = value); }
    }

    public SidebarTone SidebarColour
    {
        get => Current.SidebarTone;
        set { if (!_syncing && value != Current.SidebarTone) _appearance.ChangeDesign(a => a.SidebarTone = value); }
    }

    public PageTransition Transition
    {
        get => Current.PageTransition;
        set { if (!_syncing && value != Current.PageTransition) _appearance.ChangeDesign(a => a.PageTransition = value); }
    }

    public bool IconSidebar
    {
        get => Current.CompactSidebar;
        set { if (!_syncing) _appearance.ChangeDesign(a => a.CompactSidebar = value); }
    }

    public bool GradientButtons
    {
        get => Current.GradientButtons;
        set { if (!_syncing) _appearance.ChangeDesign(a => a.GradientButtons = value); }
    }

    public string GradientColour
    {
        get => Current.GradientColor ?? "";
        set
        {
            if (_syncing) return;
            if (string.IsNullOrWhiteSpace(value))
            {
                DesignError = null;
                _appearance.ChangeDesign(a => a.GradientColor = null);
            }
            else if (ColorUtil.TryParseHex(value, out var color))
            {
                DesignError = null;
                _appearance.ChangeDesign(a => a.GradientColor = ColorUtil.ToHex(color));
            }
            else
            {
                DesignError = Loc.Get("Appearance.UseRGBOrRRGGBBEG");
            }
        }
    }

    public double MaxBlur => DesignTokens.MaxBlur;

    public double BackgroundBlur
    {
        get => Current.BackgroundBlur;
        set { if (!_syncing) _appearance.ChangeDesign(a => a.BackgroundBlur = Math.Round(Math.Clamp(value, 0, DesignTokens.MaxBlur))); }
    }

    public int BrandLimit => DesignTokens.BrandNameLimit;

    public string BrandName
    {
        get => Current.BrandName ?? "";
        set
        {
            if (_syncing) return;
            if (!NameFilter.IsAllowed(value))
            {
                DesignError = Loc.Get("Welcome.Name.NotAllowed");
                return;
            }
            DesignError = null;
            _appearance.ChangeDesign(a => a.BrandName = WelcomeName.Clean(value));
        }
    }

    public bool HasBrandLogo => Current.BrandLogo is not null;

    public bool ShowTagline
    {
        get => !Current.HideTagline;
        set { if (!_syncing) _appearance.ChangeDesign(a => a.HideTagline = !value); }
    }

    [ObservableProperty]
    private string? _designError;

    [RelayCommand]
    private void ChooseBrandLogo()
    {
        var filter = "Images|" + string.Join(';', AppearanceService.SupportedImageExtensions.Select(e => "*" + e));
        if (_files.OpenFile(Loc.Get("LaunchScreen.ChooseALogo"), filter) is not { } path) return;
        if (_appearance.SetBrandLogo(path) is { } error) _dialogs.Show(Loc.Get("Appearance.CouldntUseThatImage"), error, DialogKind.Warning);
    }

    [RelayCommand]
    private void RemoveBrandLogo() => _appearance.ChangeDesign(a => a.BrandLogo = null);

    // ===== Your name =====

    public int NameLimit => WelcomeName.MaxLength;

    public string YourName
    {
        get => _settings.Current.Welcome.Name ?? "";
        set
        {
            if (!NameFilter.IsAllowed(value))
            {
                YourNameError = Loc.Get("Welcome.Name.NotAllowed");
                return;
            }
            YourNameError = null;
            _settings.Current.Welcome.Name = WelcomeName.Clean(value);
            _settings.Save();
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private string? _yourNameError;

    /// <summary>Only shown once the secret room has been unlocked on this PC.</summary>
    public bool MoscowAvailable => _settings.Current.SecretRoomUnlocked;

    public bool MoscowScene
    {
        get => _settings.Current.Welcome.MoscowScene;
        set
        {
            _settings.Current.Welcome.MoscowScene = value;
            if (value) _settings.Current.Welcome.BerlinScene = false;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(BerlinScene));
        }
    }

    public IReadOnlyList<Choice<Weather>> WeatherChoices { get; } =
    [
        new(Weather.Random, () => Loc.Get("Weather.Random")),
        new(Weather.Clear, () => Loc.Get("Weather.Clear")),
        new(Weather.PartlyCloudy, () => Loc.Get("Weather.PartlyCloudy")),
        new(Weather.Cloudy, () => Loc.Get("Weather.Cloudy")),
        new(Weather.Rain, () => Loc.Get("Weather.Rain")),
        new(Weather.HeavyRain, () => Loc.Get("Weather.HeavyRain")),
        new(Weather.Storm, () => Loc.Get("Weather.Storm")),
        new(Weather.Wind, () => Loc.Get("Weather.Wind")),
        new(Weather.Snow, () => Loc.Get("Weather.Snow")),
        new(Weather.Blizzard, () => Loc.Get("Weather.Blizzard")),
        new(Weather.Fog, () => Loc.Get("Weather.Fog")),
        new(Weather.Off, () => Loc.Get("Weather.Off"))
    ];

    public Weather MoscowWeatherChoice
    {
        get => _settings.Current.Welcome.MoscowWeather;
        set
        {
            _settings.Current.Welcome.MoscowWeather = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>The jet flyovers are dev only for now, and need the room to be open.</summary>
    public bool MoscowExtrasAvailable => MoscowAvailable && MoscowWeather.ExtrasAvailable;

    public bool MoscowJets
    {
        get => _settings.Current.Welcome.MoscowJets;
        set
        {
            _settings.Current.Welcome.MoscowJets = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public bool BerlinAvailable => WelcomeViewModel.BerlinAvailable;

    /// <summary>One city at a time, so turning one on turns the other off.</summary>
    public bool BerlinScene
    {
        get => _settings.Current.Welcome.BerlinScene;
        set
        {
            _settings.Current.Welcome.BerlinScene = value;
            if (value) _settings.Current.Welcome.MoscowScene = false;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MoscowScene));
        }
    }

    // ===== Winter theme =====

    public IReadOnlyList<Choice<WinterMode>> WinterChoices { get; } =
    [
        new(WinterMode.Automatic, () => Loc.Get("Appearance.Winter.Automatic")),
        new(WinterMode.Always, () => Loc.Get("Appearance.Winter.Always")),
        new(WinterMode.Off, () => Loc.Get("Appearance.Winter.Off"))
    ];

    public bool WinterAvailable => WinterSeason.Available;

    public bool ChristmasMode
    {
        get => _settings.Current.Winter.ChristmasMode;
        set
        {
            _settings.Current.Winter.ChristmasMode = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public WinterMode WinterTheme
    {
        get => _settings.Current.Winter.Mode;
        set
        {
            _settings.Current.Winter.Mode = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public bool WinterSnow
    {
        get => _settings.Current.Winter.Snow;
        set
        {
            _settings.Current.Winter.Snow = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    // ===== App size =====

    public bool HighContrast
    {
        get => Current.HighContrast;
        set { if (value != Current.HighContrast) _appearance.ChangeDesign(a => a.HighContrast = value); }
    }

    public bool ReduceMotion
    {
        get => Current.ReduceMotion;
        set { if (value != Current.ReduceMotion) _appearance.ChangeDesign(a => a.ReduceMotion = value); }
    }

    public IReadOnlyList<Choice<double>> ScaleChoices { get; } =
        [new(0.85, "85%"), new(1d, "100%"), new(1.15, "115%"), new(1.3, "130%")];

    public double UiScale
    {
        get => ScaleChoices.FirstOrDefault(c => Math.Abs(c.Value - _settings.Current.Window.Scale) < 0.01)?.Value ?? 1;
        set
        {
            _settings.Current.Window.Scale = value;
            _settings.Save();
            if (System.Windows.Application.Current is { } app) app.Resources["App.Scale"] = value;
            OnPropertyChanged();
        }
    }

    // ===== Sidebar =====

    public ObservableCollection<SidebarRow> SidebarRows { get; } = [];

    private SidebarSettings Sidebar => _settings.Current.Sidebar;

    private void LoadSidebarRows()
    {
        SidebarRows.Clear();
        foreach (var page in SidebarLayout.Arrange(Sidebar))
            SidebarRows.Add(new SidebarRow(page, !Sidebar.Hidden.Contains(page), OnSidebarRowShownChanged));
    }

    private void OnSidebarRowShownChanged(SidebarRow row, bool shown)
    {
        Sidebar.Hidden.Remove(row.Title);
        if (!shown && row.CanHide) Sidebar.Hidden.Add(row.Title);
        _settings.Save();
    }

    private void MoveSidebarRow(SidebarRow row, int offset)
    {
        var index = SidebarRows.IndexOf(row);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= SidebarRows.Count) return;

        SidebarRows.Move(index, target);
        Sidebar.Order = SidebarRows.Select(r => r.Title).ToList();
        _settings.Save();
    }

    [RelayCommand]
    private void MoveSidebarUp(SidebarRow row) => MoveSidebarRow(row, -1);

    [RelayCommand]
    private void MoveSidebarDown(SidebarRow row) => MoveSidebarRow(row, 1);

    [RelayCommand]
    private void ResetSidebar()
    {
        Sidebar.Order.Clear();
        Sidebar.Hidden.Clear();
        _settings.Save();
        LoadSidebarRows();
    }

    // ===== Language =====

    public IReadOnlyList<LanguageOption> Languages => Loc.Languages;

    public LanguageOption SelectedLanguage
    {
        get => Loc.Languages.First(l => l.Code == Loc.Code);
        set
        {
            if (value is null || value.Code == Loc.Code) return;
            Loc.Apply(value.Code);
            _settings.Current.Language = value.Code;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    // ===== Roblox font =====

    private RobloxFontSettings RobloxFontOptions => _settings.Current.RobloxFont;

    public bool RobloxFontEnabled
    {
        get => RobloxFontOptions.Enabled;
        set
        {
            if (value && RobloxFontOptions.FontFile is null)
            {
                _dialogs.Show(Loc.Get("Appearance.ChooseAFontFirst"), Loc.Get("Appearance.PickAFontFileOrUse"), DialogKind.Info);
            }
            else if (value && !_dialogs.Confirm(Loc.Get("Appearance.ChangeRobloxsFonts"),
                         Loc.Get("Appearance.ThisEditsFontSettingsInsideNexstraps"),
                         Loc.Get("Appearance.TurnOn")))
            {
                // Declined: the toggle goes back below.
            }
            else
            {
                RobloxFontOptions.Enabled = value;
                _settings.Save();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(RobloxFontStatus));
        }
    }

    public string RobloxFontName => RobloxFontOptions.DisplayName ?? Loc.Get("Appearance.NoneChosen");

    public string RobloxFontStatus
    {
        get
        {
            if (!RobloxFontOptions.Enabled) return Loc.Get("Appearance.OffRobloxUsesItsOwnFonts");
            return _client.State.Preferred?.Source == InstallationSource.Nexstrap
                ? Loc.Get("Appearance.OnAppliedEachTimeYouStart")
                : Loc.Get("Appearance.OnButPlayIsntUsingA");
        }
    }

    [RelayCommand]
    private void ChooseRobloxFontFile()
    {
        if (_files.OpenFile(Loc.Get("Appearance.ChooseAFontForRoblox"), "Fonts (*.ttf;*.otf)|*.ttf;*.otf") is not { } path) return;
        ShowRobloxFontResult(_robloxFont.SetFontFile(path));
    }

    [RelayCommand]
    private void UseNexstrapFontForRoblox() => ShowRobloxFontResult(_robloxFont.SetInstalledFont(Current.FontFamily));

    private void ShowRobloxFontResult(string? error)
    {
        if (error is not null) _dialogs.Show(Loc.Get("Appearance.CouldntUseThatFont"), error, DialogKind.Warning);
        OnPropertyChanged(nameof(RobloxFontName));
    }

    // ===== Roblox sound and cursor =====

    private RobloxModSettings Mods => _settings.Current.RobloxMods;

    public string DeathSoundName => Mods.DeathSoundName ?? Loc.Get("Appearance.RobloxDefault");

    public string CursorName => Mods.CursorName ?? Loc.Get("Appearance.RobloxDefault");

    public bool HasDeathSound => Mods.DeathSoundFile is not null;

    public bool HasCursor => Mods.CursorFile is not null;

    public bool ModsWontApply => (HasDeathSound || HasCursor) && _client.State.Preferred?.Source != InstallationSource.Nexstrap;

    [RelayCommand]
    private void ChooseDeathSound()
    {
        if (_files.OpenFile(Loc.Get("Appearance.ChooseSoundFile"), "Ogg (*.ogg)|*.ogg") is { } path) ShowModResult(_mods.SetDeathSound(path));
    }

    [RelayCommand]
    private void ChooseCursor()
    {
        if (_files.OpenFile(Loc.Get("Appearance.ChooseCursorFile"), "PNG (*.png)|*.png") is { } path) ShowModResult(_mods.SetCursor(path));
    }

    [RelayCommand]
    private void RemoveDeathSound()
    {
        _mods.ClearDeathSound();
        ShowModResult(null);
    }

    [RelayCommand]
    private void RemoveCursor()
    {
        _mods.ClearCursor();
        ShowModResult(null);
    }

    private void ShowModResult(string? error)
    {
        if (error is not null) _dialogs.Show(Loc.Get("Appearance.CouldntUseThatFile"), error, DialogKind.Warning);
        foreach (var name in new[] { nameof(DeathSoundName), nameof(CursorName), nameof(HasDeathSound), nameof(HasCursor), nameof(ModsWontApply) })
            OnPropertyChanged(name);
    }

    // ===== Background =====

    public IReadOnlyList<Choice<BackgroundFit>> FitChoices { get; } =
    [
        new(BackgroundFit.Fill, () => Loc.Get("Appearance.FillCropToCover")),
        new(BackgroundFit.Fit, () => Loc.Get("Appearance.FitShowWholeImage")),
        new(BackgroundFit.Stretch, () => Loc.Get("Appearance.Stretch")),
        new(BackgroundFit.Center, () => Loc.Get("Appearance.CenterOriginalSize")),
        new(BackgroundFit.Tile, () => Loc.Get("Appearance.Tile"))
    ];

    public IReadOnlyList<Choice<BackgroundAnchor>> AnchorChoices { get; } =
    [
        new(BackgroundAnchor.Center, () => Loc.Get("Appearance.Center")),
        new(BackgroundAnchor.Top, () => Loc.Get("Appearance.Top")),
        new(BackgroundAnchor.Bottom, () => Loc.Get("Appearance.Bottom")),
        new(BackgroundAnchor.Left, () => Loc.Get("Appearance.Left")),
        new(BackgroundAnchor.Right, () => Loc.Get("Appearance.Right"))
    ];

    public bool HasBackground => Current.BackgroundImage is not null;

    public ImageSource? BackgroundPreview => Current.BackgroundImage is { } path ? _theme.LoadImage(path) : null;

    public double BackgroundOpacityPercent
    {
        get => Math.Round(Current.BackgroundOpacity * 100);
        set => _appearance.SetBackgroundOpacity(value / 100.0);
    }

    public BackgroundFit SelectedFit
    {
        get => Current.BackgroundFit;
        set { if (!_syncing && value != Current.BackgroundFit) _appearance.SetBackgroundFit(value); }
    }

    public BackgroundAnchor SelectedAnchor
    {
        get => Current.BackgroundAnchor;
        set { if (!_syncing && value != Current.BackgroundAnchor) _appearance.SetBackgroundAnchor(value); }
    }

    [RelayCommand]
    private void ChooseBackground()
    {
        var filter = "Images|" + string.Join(';', AppearanceService.SupportedImageExtensions.Select(e => "*" + e));
        var path = _files.OpenFile(Loc.Get("Appearance.ChooseABackgroundImage"), filter);
        if (path is null) return;

        if (_appearance.SetBackgroundFromFile(path) is { } error)
            _dialogs.Show(Loc.Get("Appearance.CouldntUseThatImage"), error, DialogKind.Warning);
    }

    [RelayCommand]
    private void RemoveBackground() => _appearance.ClearBackground();

    // ===== Presets & saved themes =====

    public IReadOnlyList<ThemeProfile> Presets => _appearance.Presets;

    public ObservableCollection<ThemeProfile> SavedProfiles { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveProfileCommand))]
    private string _newProfileName = "";

    [RelayCommand]
    private void ApplyPreset(ThemeProfile preset) => _appearance.ApplyProfile(preset);

    private bool CanSaveProfile() => !string.IsNullOrWhiteSpace(NewProfileName);

    [RelayCommand(CanExecute = nameof(CanSaveProfile))]
    private void SaveProfile()
    {
        var name = NewProfileName.Trim();
        if (_appearance.ProfileExists(name) &&
            !_dialogs.Confirm(Loc.Get("Appearance.ReplaceTheme"), Loc.Format("Appearance.AThemeCalledAlreadyExistsReplace", name), Loc.Get("Appearance.Replace")))
            return;

        try
        {
            _appearance.SaveProfile(name);
            NewProfileName = "";
            RefreshSavedProfiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Show(Loc.Get("Appearance.CouldntSaveTheme"), ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private void ApplySaved(ThemeProfile profile) => _appearance.ApplyProfile(profile);

    [RelayCommand]
    private void DeleteSaved(ThemeProfile profile)
    {
        if (!_dialogs.Confirm(Loc.Get("Appearance.DeleteTheme"), Loc.Format("Appearance.WillBeRemovedYourCurrentLook", profile.Name), Loc.Get("Appearance.Delete")))
            return;
        try
        {
            _appearance.DeleteProfile(profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Show(Loc.Get("Appearance.CouldntDeleteTheme"), ex.Message, DialogKind.Error);
        }
        RefreshSavedProfiles();
    }

    [RelayCommand]
    private void ExportSaved(ThemeProfile profile)
    {
        var path = _files.SaveFile(Loc.Get("Appearance.ExportTheme"), ThemeFileFilter, profile.Name + ".json");
        if (path is null) return;
        try
        {
            _appearance.ExportProfile(profile, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Show(Loc.Get("Appearance.CouldntExportTheme"), ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private void ImportProfile()
    {
        var path = _files.OpenFile(Loc.Get("Appearance.ImportTheme2"), ThemeFileFilter);
        if (path is null) return;
        try
        {
            var profile = _appearance.ImportProfile(path);
            RefreshSavedProfiles();
            if (_dialogs.Confirm(Loc.Get("Appearance.ThemeImported"), Loc.Format("Appearance.WasAddedToYourThemesApply", profile.Name), Loc.Get("Appearance.Apply"), Loc.Get("Appearance.Later")))
                _appearance.ApplyProfile(profile);
        }
        catch (InvalidDataException ex)
        {
            _dialogs.Show(Loc.Get("Appearance.CouldntImportTheme"), ex.Message, DialogKind.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Show(Loc.Get("Appearance.CouldntImportTheme"), ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private void ResetAppearance()
    {
        if (_dialogs.Confirm(Loc.Get("Appearance.ResetAppearance2"),
                Loc.Get("Appearance.ThemeAccentColourFontAndBackground"), Loc.Get("Appearance.Reset")))
            _appearance.Reset();
    }

    public bool HasSavedProfiles => SavedProfiles.Count > 0;

    private void RefreshSavedProfiles()
    {
        SavedProfiles.Clear();
        foreach (var p in _appearance.LoadSavedProfiles()) SavedProfiles.Add(p);
        OnPropertyChanged(nameof(HasSavedProfiles));
    }

    // ===== Lifecycle =====

    public override void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(MoscowAvailable));
        OnPropertyChanged(nameof(MoscowExtrasAvailable));
        OnPropertyChanged(nameof(MoscowScene));
        if (_fontsRequested) return;
        _fontsRequested = true;
        _ = LoadFontsAsync();
    }

    /// <summary>Re-reads every bound value after a change (from this page, Home or a profile).</summary>
    private void SyncFromSettings()
    {
        _syncing = true;
        try
        {
            if (!string.Equals(AccentHex, Current.AccentColor, StringComparison.OrdinalIgnoreCase)
                && !(ColorUtil.TryParseHex(AccentHex, out var typed) && ColorUtil.ToHex(typed) == Current.AccentColor))
            {
                AccentHex = Current.AccentColor;
                AccentError = null;
            }
            OnPropertyChanged(nameof(IsDark));
            OnPropertyChanged(nameof(IsLight));
            OnPropertyChanged(nameof(CurrentFontName));
            OnPropertyChanged(nameof(HasBackground));
            OnPropertyChanged(nameof(BackgroundPreview));
            OnPropertyChanged(nameof(BackgroundOpacityPercent));
            OnPropertyChanged(nameof(SelectedFit));
            OnPropertyChanged(nameof(SelectedAnchor));
            foreach (var name in new[] { nameof(Corners), nameof(Cards), nameof(SidebarColour), nameof(Transition), nameof(IconSidebar), nameof(GradientButtons), nameof(GradientColour), nameof(BackgroundBlur), nameof(BrandName), nameof(HasBrandLogo), nameof(ShowTagline) })
                OnPropertyChanged(name);
        }
        finally
        {
            _syncing = false;
        }
        SyncSelectedFont();
    }
}
