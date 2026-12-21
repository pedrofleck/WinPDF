using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinPDF.Helpers;
using WinPDF.ViewModels;

namespace WinPDF.Views;

/// <summary>
/// Full-page Settings view containing Windows 11 card-styled preferences and app information.
/// </summary>
public sealed partial class SettingsView : Page
{
    private const double ResponsiveBreakpoint = 960.0;
    private Storyboard? _entranceStoryboard;
    private bool _isUpdatingLanguageCombo;

    /// <summary>
    /// Gets the settings view model.
    /// </summary>
    public SettingsViewModel ViewModel { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsView"/> class.
    /// </summary>
    public SettingsView()
        : this(App.CurrentApp.WindowManager.ActiveSession?.SettingsViewModel
            ?? throw new InvalidOperationException("No active window session."))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsView"/> class bound to the specified settings view model.
    /// </summary>
    /// <param name="viewModel">The owning window's settings view model.</param>
    public SettingsView(SettingsViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        SizeChanged += OnSettingsViewSizeChanged;
        Loaded += OnSettingsViewLoaded;
        Unloaded += OnSettingsViewUnloaded;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.AvailableLanguages))
        {
            RebuildLanguageComboBox();
        }
        else if (e.PropertyName == nameof(SettingsViewModel.SelectedLanguage) && !_isUpdatingLanguageCombo)
        {
            SyncLanguageComboBoxSelection();
        }
    }

    private void OnSettingsViewLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateLayoutForWidth(ActualWidth);
        if (PixSupportButton is not null)
        {
            PixSupportButton.Visibility = ViewModel.IsBrazilRegion ? Visibility.Visible : Visibility.Collapsed;
        }
        ViewModel.RefreshLogSize();
        RebuildLanguageComboBox();
    }

    private void OnSettingsViewUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnSettingsViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateLayoutForWidth(e.NewSize.Width);
    }

    /// <summary>
    /// Plays the standard Windows 11 Fluent cascading downward entrance animation ("descendo")
    /// across the settings header, preference groups, and about panel.
    /// </summary>
    public void PlayEntranceAnimation()
    {
        if (SettingsHeaderTitle is null)
        {
            return;
        }

        _entranceStoryboard?.Stop();

        (UIElement Element, CompositeTransform Transform, int DelayMs)[] targets =
        [
            (SettingsHeaderTitle, SettingsHeaderTransform, 0),
            (AppearanceSectionPanel, AppearanceSectionTransform, 25),
            (ViewingSectionPanel, ViewingSectionTransform, 50),
            (AboutPanel, AboutPanelTransform, 45),
            (AnnotationsSectionPanel, AnnotationsSectionTransform, 75),
            (AdvancedSectionPanel, AdvancedSectionTransform, 90),
        ];

        var sb = new Storyboard();
        var moveEase = new ExponentialEase { Exponent = 5.0, EasingMode = EasingMode.EaseOut };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        foreach (var (element, transform, delayMs) in targets)
        {
            if (element is null || transform is null)
            {
                continue;
            }

            element.Opacity = 0.0;
            transform.TranslateY = -28.0;

            var translateAnim = new DoubleAnimation
            {
                From = -28.0,
                To = 0.0,
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                Duration = new Duration(TimeSpan.FromMilliseconds(320)),
                EasingFunction = moveEase
            };
            Storyboard.SetTarget(translateAnim, transform);
            Storyboard.SetTargetProperty(translateAnim, "TranslateY");
            sb.Children.Add(translateAnim);

            var opacityAnim = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = fadeEase
            };
            Storyboard.SetTarget(opacityAnim, element);
            Storyboard.SetTargetProperty(opacityAnim, "Opacity");
            sb.Children.Add(opacityAnim);
        }

        sb.Completed += (_, _) =>
        {
            foreach (var (element, transform, _) in targets)
            {
                if (element is not null && transform is not null)
                {
                    element.Opacity = 1.0;
                    transform.TranslateY = 0.0;
                }
            }
        };

        _entranceStoryboard = sb;
        sb.Begin();
    }

    private void UpdateLayoutForWidth(double width)
    {
        if (width <= 0)
        {
            return;
        }

        if (SettingsRootGrid is not null)
        {
            SettingsRootGrid.Margin = width < 640.0
                ? new Thickness(20, 32, 20, 32)
                : new Thickness(36, 40, 36, 36);
        }

        if (width >= ResponsiveBreakpoint)
        {
            CardsColumn.MaxWidth = double.PositiveInfinity;
            SpacerColumn.Width = new GridLength(48);
            SpacerColumn.MinWidth = 48;
            AboutColumn.Width = new GridLength(300);

            Grid.SetRow(AboutPanel, 1);
            Grid.SetColumn(AboutPanel, 2);
            AboutPanel.HorizontalAlignment = HorizontalAlignment.Right;
            AboutPanel.Margin = new Thickness(0);
            AboutPanel.Width = 300;
            AboutPanel.MaxWidth = 300;
        }
        else
        {
            CardsColumn.MaxWidth = double.PositiveInfinity;
            SpacerColumn.Width = new GridLength(0);
            SpacerColumn.MinWidth = 0;
            AboutColumn.Width = new GridLength(0);

            Grid.SetRow(AboutPanel, 2);
            Grid.SetColumn(AboutPanel, 0);
            AboutPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            AboutPanel.Margin = new Thickness(0, 36, 0, 0);
            AboutPanel.Width = double.NaN;
            AboutPanel.MaxWidth = double.PositiveInfinity;
        }
    }

    /// <summary>
    /// Refreshes dynamic settings data before displaying the settings page.
    /// </summary>
    public void PrepareForDisplay()
    {
        ViewModel.RefreshLogSize();
        RebuildLanguageComboBox();
    }

    /// <inheritdoc/>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is SettingsViewModel vm)
        {
            ViewModel = vm;
        }

        PrepareForDisplay();
    }

    private void RebuildLanguageComboBox()
    {
        if (LanguageComboBox is null)
        {
            return;
        }

        _isUpdatingLanguageCombo = true;
        try
        {
            LanguageComboBox.Items.Clear();

            var systemItem = new ComboBoxItem
            {
                Content = ResourceStrings.Get(ResourceKeys.SettingsAdvancedLanguageSystem),
                Tag = string.Empty
            };
            LanguageComboBox.Items.Add(systemItem);

            var separatorItem = new ComboBoxItem
            {
                IsEnabled = false,
                IsHitTestVisible = false,
                MinHeight = 1,
                Height = 9,
                Padding = new Thickness(0),
                Content = new MenuFlyoutSeparator { Margin = new Thickness(-12, 0, -12, 0) }
            };
            LanguageComboBox.Items.Add(separatorItem);

            ComboBoxItem selectedItem = systemItem;
            string currentLang = ViewModel.SelectedLanguage ?? string.Empty;
            string betaBadge = ResourceStrings.Get(ResourceKeys.SettingsAdvancedBetaBadge);

            foreach (AppLanguageInfo lang in ViewModel.AvailableLanguages)
            {
                string label = lang.IsBeta ? $"{lang.NativeName} ({betaBadge})" : lang.NativeName;
                var item = new ComboBoxItem
                {
                    Content = label,
                    Tag = lang.Code
                };
                LanguageComboBox.Items.Add(item);

                if (string.Equals(lang.Code, currentLang, StringComparison.OrdinalIgnoreCase))
                {
                    selectedItem = item;
                }
            }

            LanguageComboBox.SelectedItem = selectedItem;
        }
        finally
        {
            _isUpdatingLanguageCombo = false;
        }
    }

    private void SyncLanguageComboBoxSelection()
    {
        if (LanguageComboBox is null)
        {
            return;
        }

        _isUpdatingLanguageCombo = true;
        try
        {
            string currentLang = ViewModel.SelectedLanguage ?? string.Empty;
            ComboBoxItem? match = null;
            ComboBoxItem? fallback = null;

            foreach (object obj in LanguageComboBox.Items)
            {
                if (obj is ComboBoxItem cbi && cbi.Tag is string tag)
                {
                    if (string.IsNullOrEmpty(tag))
                    {
                        fallback = cbi;
                    }

                    if (string.Equals(tag, currentLang, StringComparison.OrdinalIgnoreCase))
                    {
                        match = cbi;
                        break;
                    }
                }
            }

            LanguageComboBox.SelectedItem = match ?? fallback;
        }
        finally
        {
            _isUpdatingLanguageCombo = false;
        }
    }

    private void OnLanguageComboBoxSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingLanguageCombo || LanguageComboBox?.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        if (item.Tag is string code)
        {
            bool changed = !string.Equals(ViewModel.SelectedLanguage, code, StringComparison.OrdinalIgnoreCase);
            _isUpdatingLanguageCombo = true;
            try
            {
                ViewModel.SelectedLanguage = code;
            }
            finally
            {
                _isUpdatingLanguageCombo = false;
            }

            if (ViewModel.IsPreReleaseBuild && changed && AppLanguageCatalog.IsBeta(code))
            {
                _ = ShowBetaLanguageFeedbackDialogAsync(code);
            }
        }
    }

    private async Task ShowBetaLanguageFeedbackDialogAsync(string languageCode)
    {
        if (XamlRoot is null)
        {
            return;
        }

        string nativeName = ViewModel.GetSelectedLanguageDisplayName() ?? languageCode;
        var bodyText = new TextBlock
        {
            Text = ResourceStrings.Format(ResourceKeys.DialogBetaLanguageContent, nativeName),
            TextWrapping = TextWrapping.Wrap
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = ResourceStrings.Get(ResourceKeys.DialogBetaLanguageTitle),
            Content = bodyText,
            CloseButtonText = ResourceStrings.Get(ResourceKeys.DialogOk),
            DefaultButton = ContentDialogButton.Close
        };

        try
        {
            _ = await dialog.ShowAsync();
        }
        catch
        {
        }
    }

    private async void OnPixSupportClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var copyIcon = new FontIcon { FontSize = 14, Glyph = "\uE8C8" };
        var copyText = new TextBlock
        {
            Text = ResourceStrings.Get(ResourceKeys.DialogPixCopyButton),
            VerticalAlignment = VerticalAlignment.Center
        };
        var copyButtonContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };
        copyButtonContent.Children.Add(copyIcon);
        copyButtonContent.Children.Add(copyText);

        var copyButton = new Button
        {
            Content = copyButtonContent,
            VerticalAlignment = VerticalAlignment.Center
        };
        copyButton.Click += (_, _) =>
        {
            var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPackage.SetText(SettingsViewModel.SupportPixKey);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
            copyIcon.Glyph = "\uE73E";
            copyText.Text = ResourceStrings.Get(ResourceKeys.DialogPixCopiedButton);
        };

        var keyRow = new Grid { ColumnSpacing = 8 };
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var keyText = new TextBlock
        {
            Text = SettingsViewModel.SupportPixKey,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        Grid.SetColumn(keyText, 0);
        Grid.SetColumn(copyButton, 1);
        keyRow.Children.Add(keyText);
        keyRow.Children.Add(copyButton);

        var keyCard = new Border
        {
            Padding = new Thickness(12, 8, 8, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Child = keyRow
        };

        var body = new StackPanel { Spacing = 10, Margin = new Thickness(0, 4, 0, 0) };
        body.Children.Add(new TextBlock
        {
            Text = ResourceStrings.Get(ResourceKeys.DialogPixDescription),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        body.Children.Add(new TextBlock
        {
            Text = ResourceStrings.Get(ResourceKeys.DialogPixKeyLabel),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        body.Children.Add(keyCard);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = ResourceStrings.Get(ResourceKeys.DialogPixTitle),
            Content = body,
            CloseButtonText = ResourceStrings.Get(ResourceKeys.DialogCloseButton),
            DefaultButton = ContentDialogButton.Close
        };

        try
        {
            _ = await dialog.ShowAsync();
        }
        catch
        {
        }
    }

    private async void OnLicenseLinkClick(object sender, RoutedEventArgs e)
    {
        string title = ResourceStrings.Get(ResourceKeys.DialogLicenseTitle);
        string body = ReadBundledTextFile("LICENSE.txt");
        await ShowLegalNoticeDialogAsync(title, body);
    }

    private async void OnThirdPartyNoticesLinkClick(object sender, RoutedEventArgs e)
    {
        string title = ResourceStrings.Get(ResourceKeys.DialogThirdPartyTitle);
        string body = ReadBundledTextFile("THIRD-PARTY-NOTICES.txt");
        await ShowLegalNoticeDialogAsync(title, body);
    }

    private static string ReadBundledTextFile(string fileName)
    {
        try
        {
            string path = System.IO.Path.Combine(AppContext.BaseDirectory, fileName);
            if (System.IO.File.Exists(path))
            {
                return System.IO.File.ReadAllText(path);
            }
        }
        catch
        {
            // Fallback when file is missing or unreadable
        }

        return $"{fileName} not found.";
    }

    private async Task ShowLegalNoticeDialogAsync(string title, string contentText)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 8, -24, 0),
            Padding = new Thickness(0, 0, 20, 0),
            Content = new TextBlock
            {
                Text = contentText,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 13,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = title,
            Content = scrollViewer,
            CloseButtonText = ResourceStrings.Get(ResourceKeys.DialogCloseButton),
            DefaultButton = ContentDialogButton.Close
        };

        await dialog.ShowAsync();
    }
}
