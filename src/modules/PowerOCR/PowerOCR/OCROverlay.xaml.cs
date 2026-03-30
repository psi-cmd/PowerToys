// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

using Common.UI;
using ManagedCommon;
using Microsoft.PowerToys.Telemetry;
using PowerOCR.Helpers;
using PowerOCR.Models;
using PowerOCR.Settings;
using PowerOCR.Utilities;
using Windows.Globalization;
using Windows.Media.Ocr;

using SharedOcrLanguageHelper = Microsoft.PowerToys.Settings.UI.Library.Helpers.OcrLanguageHelper;

namespace PowerOCR;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class OCROverlay : Window
{
    private const string SearchDefaultCounterText = "-/-";
    private readonly bool isSearchHost;
    private readonly Border selectBorder = new();
    private readonly UserSettings userSettings = new(new ThrottledActionInvoker());
    private readonly System.Drawing.Rectangle screenRectangle;
    private readonly DpiScale dpiScale;
    private readonly List<ScreenTextLine> searchableLines = new();
    private readonly List<ScreenTextMatch> searchMatches = new();
    private bool isShiftDown;
    private Point clickedPoint;
    private Point shiftPoint;
    private Language? selectedLanguage;

    private bool IsSelecting { get; set; }

    private double selectLeft;
    private double selectTop;

    private double xShiftDelta;
    private double yShiftDelta;
    private bool isComboBoxReady;
    private const double ActiveOpacity = 0.4;
    private const double ActiveHighlightBorderThickness = 1.25;
    private const double InactiveHighlightBorderThickness = 1;
    private const double HighlightCornerRadius = 3;
    private const double ActiveHighlightBoundsPadding = 2;
    private const double InactiveHighlightBoundsPadding = 1.5;
    private const double DefaultTopToolbarOpacity = 1.0;
    private const double OccludingTopToolbarOpacity = 0.82;
    private const int ApproximateNoiseLengthSlack = 3;
    private static readonly HashSet<char> OcrIgnorableEdgeCharacters =
    [
        '1',
        'I',
        'L',
    ];

    private System.Drawing.Bitmap? frozenScreenBitmap;
    private int activeMatchIndex = -1;
    private bool isOcrReady;
    private int searchAnalysisVersion;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    public OCROverlay(System.Drawing.Rectangle screenRectangleParam, DpiScale dpiScaleParam, bool isSearchHostParam)
    {
        isSearchHost = isSearchHostParam;
        screenRectangle = screenRectangleParam;
        dpiScale = dpiScaleParam;

        Left = screenRectangle.Left;
        Top = screenRectangle.Top;
        Width = screenRectangle.Width / dpiScale.DpiScaleX;
        Height = screenRectangle.Height / dpiScale.DpiScaleY;

        InitializeComponent();

        Wpf.Ui.Appearance.SystemThemeWatcher.Watch(this, Wpf.Ui.Controls.WindowBackdropType.None);

        PopulateLanguageMenu();

        PreviousMatchButton.IsEnabled = false;
        NextMatchButton.IsEnabled = false;

        if (isSearchHost)
        {
            SearchPanel.Visibility = Visibility.Visible;
            SearchStatusTextBlock.Text = SearchDefaultCounterText;
            UpdateSearchPlaceholder();
        }
    }

    private void PopulateLanguageMenu()
    {
        List<Language> possibleOcrLanguages = OcrEngine.AvailableRecognizerLanguages.ToList();
        selectedLanguage = SharedOcrLanguageHelper.ResolvePreferredLanguage(userSettings.PreferredLanguage.Value, possibleOcrLanguages)
            ?? ImageMethods.GetOCRLanguage()
            ?? possibleOcrLanguages.FirstOrDefault();

        int count = 0;

        foreach (Language language in possibleOcrLanguages)
        {
            MenuItem menuItem = new() { Header = EnsureStartUpper(language.NativeName), Tag = language, IsCheckable = true };
            menuItem.IsChecked = language.LanguageTag.Equals(selectedLanguage?.LanguageTag, StringComparison.OrdinalIgnoreCase);
            LanguagesComboBox.Items.Add(new ComboBoxItem { Content = EnsureStartUpper(language.NativeName), Tag = language });
            if (language.LanguageTag.Equals(selectedLanguage?.LanguageTag, StringComparison.OrdinalIgnoreCase))
            {
                selectedLanguage = language;
                LanguagesComboBox.SelectedIndex = count;
            }

            menuItem.Click += LanguageMenuItem_Click;
            CanvasContextMenu.Items.Add(menuItem);
            count++;
        }

        isComboBoxReady = true;
    }

    private void LanguageMenuItem_Click(object sender, RoutedEventArgs e)
    {
        MenuItem menuItem = (MenuItem)sender;
        foreach (var item in CanvasContextMenu.Items)
        {
            if (item is MenuItem menuItemLoop)
            {
                menuItemLoop.IsChecked = item.Equals(menuItem);
            }
        }

        selectedLanguage = menuItem.Tag as Language;

        for (int i = 0; i < LanguagesComboBox.Items.Count; i++)
        {
            if ((LanguagesComboBox.Items[i] as ComboBoxItem)?.Tag as Language == selectedLanguage)
            {
                LanguagesComboBox.SelectedIndex = i;
                break;
            }
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        FullWindow.Rect = new Rect(0, 0, Width, Height);
        KeyDown += MainWindow_KeyDown;
        KeyUp += MainWindow_KeyUp;

        frozenScreenBitmap = ImageMethods.CaptureScreenBitmap(screenRectangle);
        BackgroundImage.Source = ImageMethods.BitmapToImageSource(frozenScreenBitmap);
        BackgroundBrush.Opacity = ActiveOpacity;

        TopButtonsStackPanel.Visibility = Visibility.Visible;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        MoveWindow(hwnd, (int)(screenRectangle.Left + 1), (int)screenRectangle.Top, (int)(screenRectangle.Width - 1), (int)screenRectangle.Height, false);
        MoveWindow(hwnd, (int)screenRectangle.Left, (int)screenRectangle.Top, (int)screenRectangle.Width, (int)screenRectangle.Height, true);

        if (isSearchHost)
        {
            _ = Dispatcher.BeginInvoke(FocusSearchBox);
        }

        await StartSearchAnalysisAsync();
    }

    private void Window_Unloaded(object sender, RoutedEventArgs e)
    {
        ScreenFindCoordinator.UnregisterOverlay(this);

        BackgroundImage.Source = null;
        BackgroundImage.UpdateLayout();
        SearchHighlightsCanvas.Children.Clear();
        frozenScreenBitmap?.Dispose();
        frozenScreenBitmap = null;

        KeyDown -= MainWindow_KeyDown;
        KeyUp -= MainWindow_KeyUp;

        Loaded -= Window_Loaded;
        Unloaded -= Window_Unloaded;

        RegionClickCanvas.MouseDown -= RegionClickCanvas_MouseDown;
        RegionClickCanvas.MouseUp -= RegionClickCanvas_MouseUp;
        RegionClickCanvas.MouseMove -= RegionClickCanvas_MouseMove;
    }

    private void MainWindow_KeyUp(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.LeftShift:
            case Key.RightShift:
                isShiftDown = false;
                clickedPoint = new Point(clickedPoint.X + xShiftDelta, clickedPoint.Y + yShiftDelta);
                break;
            default:
                break;
        }
    }

    private void MainWindow_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control)
        {
            ScreenFindCoordinator.FocusSearchHost();
            e.Handled = true;
            return;
        }

        if (HandleSearchCommand(e))
        {
            e.Handled = true;
            return;
        }

        if (SearchTextBox.IsKeyboardFocusWithin)
        {
            return;
        }

        WindowUtilities.OcrOverlayKeyDown(e.Key);
    }

    private void RegionClickCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        TopButtonsStackPanel.Visibility = Visibility.Collapsed;
        RegionClickCanvas.CaptureMouse();

        CursorClipper.ClipCursor(this);
        clickedPoint = e.GetPosition(this);
        selectBorder.Height = 1;
        selectBorder.Width = 1;

        try
        {
            RegionClickCanvas.Children.Remove(selectBorder);
        }
        catch (Exception)
        {
        }

        selectBorder.BorderThickness = new Thickness(2);
        Color borderColor = Color.FromArgb(255, 40, 118, 126);
        selectBorder.BorderBrush = new SolidColorBrush(borderColor);
        _ = RegionClickCanvas.Children.Add(selectBorder);
        Canvas.SetLeft(selectBorder, clickedPoint.X);
        Canvas.SetTop(selectBorder, clickedPoint.Y);

        IsSelecting = true;
    }

    private void RegionClickCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!IsSelecting)
        {
            return;
        }

        Point movingPoint = e.GetPosition(this);

        if (System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Shift)
        {
            if (!isShiftDown)
            {
                shiftPoint = movingPoint;
                selectLeft = Canvas.GetLeft(selectBorder);
                selectTop = Canvas.GetTop(selectBorder);
            }

            isShiftDown = true;
            xShiftDelta = movingPoint.X - shiftPoint.X;
            yShiftDelta = movingPoint.Y - shiftPoint.Y;

            double leftValue = selectLeft + xShiftDelta;
            double topValue = selectTop + yShiftDelta;

            clippingGeometry.Rect = new Rect(
                new Point(leftValue, topValue),
                new Size(selectBorder.Width, selectBorder.Height));
            Canvas.SetLeft(selectBorder, leftValue - 1);
            Canvas.SetTop(selectBorder, topValue - 1);
            return;
        }

        isShiftDown = false;

        double left = Math.Min(clickedPoint.X, movingPoint.X);
        double top = Math.Min(clickedPoint.Y, movingPoint.Y);

        selectBorder.Height = Math.Max(clickedPoint.Y, movingPoint.Y) - top;
        selectBorder.Width = Math.Max(clickedPoint.X, movingPoint.X) - left;
        selectBorder.Height += 2;
        selectBorder.Width += 2;

        clippingGeometry.Rect = new Rect(
            new Point(left, top),
            new Size(selectBorder.Width - 2, selectBorder.Height - 2));
        Canvas.SetLeft(selectBorder, left - 1);
        Canvas.SetTop(selectBorder, top - 1);
    }

    private async void RegionClickCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (IsSelecting == false)
        {
            return;
        }

        TopButtonsStackPanel.Visibility = Visibility.Visible;
        IsSelecting = false;

        CursorClipper.UnClipCursor();
        RegionClickCanvas.ReleaseMouseCapture();
        Matrix m = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice;

        Point movingPoint = e.GetPosition(this);
        movingPoint.X *= m.M11;
        movingPoint.Y *= m.M22;

        movingPoint.X = Math.Round(movingPoint.X);
        movingPoint.Y = Math.Round(movingPoint.Y);

        double xDimScaled = Canvas.GetLeft(selectBorder) * m.M11;
        double yDimScaled = Canvas.GetTop(selectBorder) * m.M22;

        System.Drawing.Rectangle regionScaled = new(
            (int)xDimScaled,
            (int)yDimScaled,
            (int)(selectBorder.Width * m.M11),
            (int)(selectBorder.Height * m.M22));

        string grabbedText;

        try
        {
            RegionClickCanvas.Children.Remove(selectBorder);
            clippingGeometry.Rect = new Rect(0, 0, 0, 0);
        }
        catch
        {
        }

        if (regionScaled.Width < 3 || regionScaled.Height < 3)
        {
            BackgroundBrush.Opacity = 0;
            Logger.LogInfo($"Getting clicked word, {selectedLanguage?.LanguageTag}");
            grabbedText = frozenScreenBitmap is not null
                ? await ImageMethods.GetClickedWord(frozenScreenBitmap, new Point(xDimScaled, yDimScaled), selectedLanguage)
                : await ImageMethods.GetClickedWord(this, new Point(xDimScaled, yDimScaled), selectedLanguage);
        }
        else
        {
            if (TableMenuItem.IsChecked)
            {
                Logger.LogInfo($"Getting region as table, {selectedLanguage?.LanguageTag}");
                grabbedText = frozenScreenBitmap is not null
                    ? await OcrExtensions.GetRegionsTextAsTableAsync(frozenScreenBitmap, regionScaled, selectedLanguage, dpiScale)
                    : await OcrExtensions.GetRegionsTextAsTableAsync(this, regionScaled, selectedLanguage);
            }
            else
            {
                Logger.LogInfo($"Standard region capture, {selectedLanguage?.LanguageTag}");
                grabbedText = frozenScreenBitmap is not null
                    ? await ImageMethods.GetRegionsText(frozenScreenBitmap, regionScaled, selectedLanguage)
                    : await ImageMethods.GetRegionsText(this, regionScaled, selectedLanguage);

                if (SingleLineMenuItem.IsChecked)
                {
                    Logger.LogInfo("Making grabbed text single line");
                    grabbedText = grabbedText.MakeStringSingleLine();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(grabbedText))
        {
            BackgroundBrush.Opacity = ActiveOpacity;
            return;
        }

        if (!CopyTextAndClose(grabbedText))
        {
            BackgroundBrush.Opacity = ActiveOpacity;
        }
    }

    private void CancelMenuItem_Click(object sender, RoutedEventArgs e)
    {
        WindowUtilities.CloseAllOCROverlays();
        PowerToysTelemetry.Log.WriteEvent(new PowerOCR.Telemetry.PowerOCRCancelledEvent());
    }

    private void LanguagesComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox languageComboBox || !isComboBoxReady)
        {
            return;
        }

        int selection = languageComboBox.SelectedIndex;
        selectedLanguage = (languageComboBox.SelectedItem as ComboBoxItem)?.Tag as Language;

        if (selectedLanguage == null)
        {
            return;
        }

        Logger.LogInfo($"Changed language to {selectedLanguage?.LanguageTag}");

        foreach (var item in CanvasContextMenu.Items)
        {
            if (item is MenuItem menuItemLoop)
            {
                menuItemLoop.IsChecked = menuItemLoop.Tag as Language == selectedLanguage;
            }
        }

        switch (selection)
        {
            case 0:
                WindowUtilities.OcrOverlayKeyDown(Key.D1);
                break;
            case 1:
                WindowUtilities.OcrOverlayKeyDown(Key.D2);
                break;
            case 2:
                WindowUtilities.OcrOverlayKeyDown(Key.D3);
                break;
            case 3:
                WindowUtilities.OcrOverlayKeyDown(Key.D4);
                break;
            case 4:
                WindowUtilities.OcrOverlayKeyDown(Key.D5);
                break;
            case 5:
                WindowUtilities.OcrOverlayKeyDown(Key.D6);
                break;
            case 6:
                WindowUtilities.OcrOverlayKeyDown(Key.D7);
                break;
            case 7:
                WindowUtilities.OcrOverlayKeyDown(Key.D8);
                break;
            case 8:
                WindowUtilities.OcrOverlayKeyDown(Key.D9);
                break;
            default:
                break;
        }

        _ = StartSearchAnalysisAsync();
    }

    private void SingleLineMenuItem_Click(object sender, RoutedEventArgs e)
    {
        bool isActive = CheckIfCheckingOrUnchecking(sender);
        WindowUtilities.OcrOverlayKeyDown(Key.S, isActive);
    }

    private void TableToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool isActive = CheckIfCheckingOrUnchecking(sender);
        WindowUtilities.OcrOverlayKeyDown(Key.T, isActive);
    }

    private void SettingsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        WindowUtilities.CloseAllOCROverlays();
        SettingsDeepLink.OpenSettings(SettingsDeepLink.SettingsWindow.PowerOCR);
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!isSearchHost)
        {
            return;
        }

        UpdateSearchPlaceholder();
        ScreenFindCoordinator.NotifyQueryChanged(SearchTextBox.Text);
    }

    private void SearchTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleSearchCommand(e))
        {
            e.Handled = true;
        }
    }

    private void PreviousMatchButton_Click(object sender, RoutedEventArgs e)
    {
        ScreenFindCoordinator.NavigateMatches(-1);
    }

    private void NextMatchButton_Click(object sender, RoutedEventArgs e)
    {
        ScreenFindCoordinator.NavigateMatches(1);
    }

    private static bool CheckIfCheckingOrUnchecking(object? sender)
    {
        if (sender is ToggleButton tb && tb.IsChecked is not null)
        {
            return tb.IsChecked.Value;
        }

        if (sender is MenuItem mi)
        {
            return mi.IsChecked;
        }

        return false;
    }

    internal void KeyPressed(Key key, bool? isActive)
    {
        switch (key)
        {
            case Key.S:
                if (isActive is null)
                {
                    SingleLineMenuItem.IsChecked = !SingleLineMenuItem.IsChecked;
                }
                else
                {
                    SingleLineMenuItem.IsChecked = isActive.Value;
                }

                break;
            case Key.T:
                if (isActive is null)
                {
                    TableToggleButton.IsChecked = !TableToggleButton.IsChecked;
                }
                else
                {
                    TableToggleButton.IsChecked = isActive.Value;
                }

                break;
            case Key.D1:
            case Key.D2:
            case Key.D3:
            case Key.D4:
            case Key.D5:
            case Key.D6:
            case Key.D7:
            case Key.D8:
            case Key.D9:
                int numberPressed = (int)key - 34;
                int numberOfLanguages = LanguagesComboBox.Items.Count;

                if (numberPressed <= numberOfLanguages
                    && numberPressed - 1 >= 0
                    && numberPressed - 1 != LanguagesComboBox.SelectedIndex
                    && isComboBoxReady)
                {
                    LanguagesComboBox.SelectedIndex = numberPressed - 1;
                }

                break;
            default:
                break;
        }
    }

    public System.Drawing.Rectangle GetScreenRectangle()
    {
        return screenRectangle;
    }

    internal bool IsSearchHostOverlay => isSearchHost;

    internal int MatchCount => searchMatches.Count;

    internal void FocusSearchBox()
    {
        if (!isSearchHost)
        {
            return;
        }

        _ = SearchTextBox.Focus();
        SearchTextBox.CaretIndex = SearchTextBox.Text.Length;
    }

    internal int RefreshSearchMatches(string query, bool includeApproximateCandidates)
    {
        searchMatches.Clear();
        activeMatchIndex = -1;

        if (!isOcrReady || string.IsNullOrWhiteSpace(query))
        {
            DrawSearchHighlights();
            return 0;
        }

        searchMatches.AddRange(
            searchableLines.SelectMany(line => GetSearchMatches(line, query, includeApproximateCandidates)));

        DrawSearchHighlights();
        return searchMatches.Count;
    }

    internal void SetActiveMatchIndex(int localIndex)
    {
        activeMatchIndex = localIndex >= 0 && localIndex < searchMatches.Count ? localIndex : -1;
        DrawSearchHighlights();
    }

    internal void UpdateSearchSummary(string query, int totalMatches, int activeMatchDisplayIndex)
    {
        if (!isSearchHost)
        {
            return;
        }

        SearchStatusTextBlock.Text = GetSearchCounterText(query, totalMatches, activeMatchDisplayIndex);
        UpdateSearchPlaceholder();

        bool hasMultipleMatches = totalMatches > 1;
        PreviousMatchButton.IsEnabled = hasMultipleMatches;
        NextMatchButton.IsEnabled = hasMultipleMatches;
    }

    private string GetSearchCounterText(string query, int totalMatches, int activeMatchDisplayIndex)
    {
        if (!isOcrReady || string.IsNullOrWhiteSpace(query))
        {
            return SearchDefaultCounterText;
        }

        if (totalMatches <= 0)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0}/{1}", 0, 0);
        }

        return string.Format(
            CultureInfo.CurrentCulture,
            "{0}/{1}",
            Math.Max(activeMatchDisplayIndex, 1),
            totalMatches);
    }

    private void UpdateSearchPlaceholder()
    {
        if (!isSearchHost)
        {
            return;
        }

        bool showPlaceholder = string.IsNullOrEmpty(SearchTextBox.Text);
        SearchPlaceholderTextBlock.Visibility = showPlaceholder ? Visibility.Visible : Visibility.Collapsed;

        if (showPlaceholder)
        {
            SearchPlaceholderTextBlock.Text = isOcrReady
                ? Properties.Resources.SearchReady
                : Properties.Resources.SearchScanning;
        }
    }

    internal bool TryCopyActiveSearchMatch()
    {
        if (activeMatchIndex < 0 || activeMatchIndex >= searchMatches.Count)
        {
            return false;
        }

        return CopyTextAndClose(searchMatches[activeMatchIndex].Text);
    }

    private async Task StartSearchAnalysisAsync()
    {
        if (selectedLanguage is null || frozenScreenBitmap is null)
        {
            searchableLines.Clear();
            searchMatches.Clear();
            isOcrReady = false;
            DrawSearchHighlights();
            ScreenFindCoordinator.NotifySearchDataReady();
            return;
        }

        int analysisVersion = ++searchAnalysisVersion;
        searchableLines.Clear();
        searchMatches.Clear();
        activeMatchIndex = -1;
        isOcrReady = false;
        DrawSearchHighlights();
        UpdateSearchSummary(SearchTextBox.Text, 0, 0);

        try
        {
            using System.Drawing.Bitmap searchBitmap = new(frozenScreenBitmap);
            List<ScreenTextLine> lines = await OcrExtensions.GetSearchableLinesAsync(
                searchBitmap,
                selectedLanguage,
                dpiScale);
            if (analysisVersion != searchAnalysisVersion)
            {
                return;
            }

            searchableLines.AddRange(lines);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to analyze frozen screen for search: {ex}");
        }
        finally
        {
            if (analysisVersion == searchAnalysisVersion)
            {
                isOcrReady = true;
                ScreenFindCoordinator.NotifySearchDataReady();
            }
        }
    }

    private bool HandleSearchCommand(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            WindowUtilities.OcrOverlayKeyDown(Key.Escape);
            return true;
        }

        if (e.Key == Key.Enter || e.Key == Key.F3)
        {
            ScreenFindCoordinator.NavigateMatches((System.Windows.Input.Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? -1 : 1);
            return true;
        }

        if (e.Key == Key.C && System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control)
        {
            return ScreenFindCoordinator.CopyActiveMatch();
        }

        return false;
    }

    private void DrawSearchHighlights()
    {
        SearchHighlightsCanvas.Children.Clear();

        for (int i = 0; i < searchMatches.Count; i++)
        {
            ScreenTextMatch match = searchMatches[i];
            bool isActiveMatch = i == activeMatchIndex;
            bool isApproximateMatch = match.Distance > 0;
            Rect renderBounds = GetHighlightRenderBounds(match.Bounds, isActiveMatch);

            Color activeBorderColor = isApproximateMatch ? Color.FromRgb(37, 99, 235) : Color.FromRgb(255, 140, 0);
            Color inactiveBorderColor = isApproximateMatch ? Color.FromRgb(96, 165, 250) : Color.FromRgb(255, 214, 10);
            Color activeBackgroundColor = isApproximateMatch ? Color.FromArgb(96, 37, 99, 235) : Color.FromArgb(92, 255, 140, 0);
            Color inactiveBackgroundColor = isApproximateMatch ? Color.FromArgb(56, 96, 165, 250) : Color.FromArgb(52, 255, 214, 10);

            Border matchBorder = new()
            {
                Width = Math.Max(0, renderBounds.Width),
                Height = Math.Max(0, renderBounds.Height),
                BorderThickness = new Thickness(isActiveMatch ? ActiveHighlightBorderThickness : InactiveHighlightBorderThickness),
                BorderBrush = new SolidColorBrush(isActiveMatch ? activeBorderColor : inactiveBorderColor),
                Background = new SolidColorBrush(isActiveMatch ? activeBackgroundColor : inactiveBackgroundColor),
                CornerRadius = new CornerRadius(HighlightCornerRadius),
                Cursor = Cursors.Hand,
                SnapsToDevicePixels = true,
                ToolTip = match.Text,
                UseLayoutRounding = true,
            };

            matchBorder.PreviewMouseLeftButtonDown += SearchMatchBorder_PreviewMouseLeftButtonDown;
            matchBorder.MouseLeftButtonUp += SearchMatchBorder_MouseLeftButtonUp;
            matchBorder.Tag = i;

            _ = SearchHighlightsCanvas.Children.Add(matchBorder);
            Canvas.SetLeft(matchBorder, renderBounds.X);
            Canvas.SetTop(matchBorder, renderBounds.Y);
        }

        UpdateTopToolbarOpacity();
    }

    private Rect GetHighlightRenderBounds(Rect bounds, bool isActiveMatch)
    {
        double left = Math.Max(0, bounds.X - (isActiveMatch ? ActiveHighlightBoundsPadding : InactiveHighlightBoundsPadding));
        double top = Math.Max(0, bounds.Y - (isActiveMatch ? ActiveHighlightBoundsPadding : InactiveHighlightBoundsPadding));
        double right = Math.Min(SearchHighlightsCanvas.ActualWidth, bounds.Right + (isActiveMatch ? ActiveHighlightBoundsPadding : InactiveHighlightBoundsPadding));
        double bottom = Math.Min(SearchHighlightsCanvas.ActualHeight, bounds.Bottom + (isActiveMatch ? ActiveHighlightBoundsPadding : InactiveHighlightBoundsPadding));

        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private void SearchMatchBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: int matchIndex })
        {
            return;
        }

        SetActiveMatchIndex(matchIndex);
        e.Handled = true;
    }

    private void SearchMatchBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: int matchIndex })
        {
            return;
        }

        if (matchIndex >= 0 && matchIndex < searchMatches.Count)
        {
            _ = CopyTextAndClose(searchMatches[matchIndex].Text);
        }

        e.Handled = true;
    }

    private static IEnumerable<ScreenTextMatch> GetSearchMatches(ScreenTextLine line, string query, bool includeApproximateCandidates)
    {
        List<ScreenTextMatch> exactMatches = GetExactSearchMatches(line, query).ToList();
        foreach (ScreenTextMatch exactMatch in exactMatches)
        {
            yield return exactMatch;
        }

        if (!includeApproximateCandidates)
        {
            yield break;
        }

        foreach (ScreenTextMatch approximateMatch in GetApproximateSearchMatches(line, query))
        {
            if (exactMatches.Any(exactMatch => SpansOverlap(exactMatch.StartIndex, exactMatch.Length, approximateMatch.StartIndex, approximateMatch.Length)))
            {
                continue;
            }

            yield return approximateMatch;
        }
    }

    private static IEnumerable<ScreenTextMatch> GetExactSearchMatches(ScreenTextLine line, string query)
    {
        if (line.Bounds.Width <= 0 || line.Bounds.Height <= 0 || string.IsNullOrEmpty(line.Text))
        {
            yield break;
        }

        bool foundDirectMatch = false;
        int searchStartIndex = 0;
        while (searchStartIndex < line.Text.Length)
        {
            int matchStartIndex = line.Text.IndexOf(query, searchStartIndex, StringComparison.CurrentCultureIgnoreCase);
            if (matchStartIndex < 0)
            {
                break;
            }

            int matchLength = query.Length;
            Rect? matchBounds = GetMatchBounds(line, matchStartIndex, matchLength);
            if (matchBounds is not null && matchBounds.Value.Width > 0 && matchBounds.Value.Height > 0)
            {
                foundDirectMatch = true;
                yield return new ScreenTextMatch
                {
                    Text = line.Text.Substring(matchStartIndex, matchLength),
                    Bounds = matchBounds.Value,
                    StartIndex = matchStartIndex,
                    Length = matchLength,
                    Distance = 0,
                };
            }

            searchStartIndex = matchStartIndex + Math.Max(matchLength, 1);
        }

        if (foundDirectMatch)
        {
            yield break;
        }

        if (!TryBuildCompactTextMap(line.Text, out string compactText, out List<int> compactToOriginalIndex))
        {
            yield break;
        }

        string compactQuery = RemoveWhitespace(query);
        if (string.IsNullOrEmpty(compactQuery))
        {
            yield break;
        }

        searchStartIndex = 0;
        while (searchStartIndex < compactText.Length)
        {
            int compactMatchStartIndex = compactText.IndexOf(compactQuery, searchStartIndex, StringComparison.CurrentCultureIgnoreCase);
            if (compactMatchStartIndex < 0)
            {
                break;
            }

            int compactMatchLength = compactQuery.Length;
            int originalMatchStartIndex = compactToOriginalIndex[compactMatchStartIndex];
            int originalMatchEndIndex = compactToOriginalIndex[compactMatchStartIndex + compactMatchLength - 1] + 1;
            Rect? matchBounds = GetMatchBounds(line, originalMatchStartIndex, originalMatchEndIndex - originalMatchStartIndex);
            if (matchBounds is not null && matchBounds.Value.Width > 0 && matchBounds.Value.Height > 0)
            {
                yield return new ScreenTextMatch
                {
                    Text = compactText.Substring(compactMatchStartIndex, compactMatchLength),
                    Bounds = matchBounds.Value,
                    StartIndex = originalMatchStartIndex,
                    Length = originalMatchEndIndex - originalMatchStartIndex,
                    Distance = 0,
                };
            }

            searchStartIndex = compactMatchStartIndex + Math.Max(compactMatchLength, 1);
        }
    }

    private static IEnumerable<ScreenTextMatch> GetApproximateSearchMatches(ScreenTextLine line, string query)
    {
        if (line.Bounds.Width <= 0 || line.Bounds.Height <= 0 || string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0)
        {
            yield break;
        }

        string trimmedQuery = query.Trim();
        int maxDistance = GetMaxApproximateDistance(trimmedQuery.Length);
        if (maxDistance == 0)
        {
            yield break;
        }

        string normalizedQuery = trimmedQuery.ToUpper(CultureInfo.CurrentCulture);
        string normalizedNoiseAwareQuery = NormalizeOcrNoiseForApproximateComparison(trimmedQuery);
        int targetWordCount = trimmedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        int maxWordsToCombine = Math.Min(line.Words.Count, Math.Max(1, targetWordCount + 2));
        List<(int StartIndex, int Length, int Distance, Rect Bounds, string Text)> candidates = new();

        for (int startWordIndex = 0; startWordIndex < line.Words.Count; startWordIndex++)
        {
            ScreenTextWord startWord = line.Words[startWordIndex];

            for (int endWordIndex = startWordIndex; endWordIndex < line.Words.Count && endWordIndex < startWordIndex + maxWordsToCombine; endWordIndex++)
            {
                ScreenTextWord endWord = line.Words[endWordIndex];
                int candidateStartIndex = startWord.StartIndex;
                int candidateLength = (endWord.StartIndex + endWord.Length) - candidateStartIndex;
                if (candidateLength <= 0 || Math.Abs(candidateLength - trimmedQuery.Length) > maxDistance + ApproximateNoiseLengthSlack)
                {
                    continue;
                }

                string candidateText = line.Text.Substring(candidateStartIndex, candidateLength);
                int distance = GetApproximateSearchDistance(normalizedQuery, normalizedNoiseAwareQuery, candidateText, maxDistance);
                if (distance > maxDistance)
                {
                    continue;
                }

                Rect? matchBounds = GetMatchBounds(line, candidateStartIndex, candidateLength);
                if (matchBounds is null || matchBounds.Value.Width <= 0 || matchBounds.Value.Height <= 0)
                {
                    continue;
                }

                candidates.Add((candidateStartIndex, candidateLength, distance, matchBounds.Value, candidateText));
            }
        }

        if (candidates.Count == 0)
        {
            yield break;
        }

        List<(int StartIndex, int Length, int Distance, Rect Bounds, string Text)> acceptedCandidates = new();
        foreach (var candidate in candidates
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => Math.Abs(candidate.Length - trimmedQuery.Length))
            .ThenBy(candidate => candidate.StartIndex))
        {
            if (acceptedCandidates.Any(existing => SpansOverlap(existing.StartIndex, existing.Length, candidate.StartIndex, candidate.Length)))
            {
                continue;
            }

            acceptedCandidates.Add(candidate);
        }

        foreach (var candidate in acceptedCandidates.OrderBy(candidate => candidate.StartIndex))
        {
            yield return new ScreenTextMatch
            {
                Text = candidate.Text,
                Bounds = candidate.Bounds,
                StartIndex = candidate.StartIndex,
                Length = candidate.Length,
                Distance = candidate.Distance,
            };
        }
    }

    private static Rect? GetMatchBounds(ScreenTextLine line, int matchStartIndex, int matchLength)
    {
        int matchEndIndex = matchStartIndex + matchLength;
        List<ScreenTextWord> matchedWords = line.Words
            .Where(word => word.StartIndex < matchEndIndex && word.StartIndex + word.Length > matchStartIndex)
            .ToList();

        if (matchedWords.Count == 0)
        {
            return null;
        }

        Rect bounds = matchedWords[0].Bounds;
        foreach (ScreenTextWord matchedWord in matchedWords.Skip(1))
        {
            bounds.Union(matchedWord.Bounds);
        }

        return bounds;
    }

    private static bool SpansOverlap(int firstStart, int firstLength, int secondStart, int secondLength)
    {
        int firstEnd = firstStart + firstLength;
        int secondEnd = secondStart + secondLength;
        return firstStart < secondEnd && secondStart < firstEnd;
    }

    private static string RemoveWhitespace(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        StringBuilder builder = new(input.Length);
        foreach (char character in input)
        {
            if (!char.IsWhiteSpace(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static string NormalizeOcrNoiseForApproximateComparison(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        StringBuilder builder = new(input.Length);
        foreach (char character in input)
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToUpper(character, CultureInfo.CurrentCulture));
            }
        }

        return builder.ToString();
    }

    private static bool TryBuildCompactTextMap(string input, out string compactText, out List<int> compactToOriginalIndex)
    {
        compactToOriginalIndex = new List<int>(input.Length);
        StringBuilder builder = new(input.Length);

        for (int index = 0; index < input.Length; index++)
        {
            if (char.IsWhiteSpace(input[index]))
            {
                continue;
            }

            builder.Append(input[index]);
            compactToOriginalIndex.Add(index);
        }

        compactText = builder.ToString();
        return compactToOriginalIndex.Count > 0 && !compactText.Equals(input, StringComparison.Ordinal);
    }

    private static int GetMaxApproximateDistance(int queryLength)
    {
        if (queryLength < 4)
        {
            return 0;
        }

        if (queryLength < 7)
        {
            return 1;
        }

        if (queryLength < 13)
        {
            return 2;
        }

        return 3;
    }

    private static int GetBoundedEditDistance(string source, string target, int maxDistance)
    {
        if (Math.Abs(source.Length - target.Length) > maxDistance)
        {
            return maxDistance + 1;
        }

        if (source.Equals(target, StringComparison.Ordinal))
        {
            return 0;
        }

        int[] previousRow = new int[target.Length + 1];
        int[] currentRow = new int[target.Length + 1];

        for (int column = 0; column <= target.Length; column++)
        {
            previousRow[column] = column;
        }

        for (int row = 1; row <= source.Length; row++)
        {
            currentRow[0] = row;
            int minimumInRow = currentRow[0];

            for (int column = 1; column <= target.Length; column++)
            {
                int substitutionCost = source[row - 1] == target[column - 1] ? 0 : 1;
                currentRow[column] = Math.Min(
                    Math.Min(previousRow[column] + 1, currentRow[column - 1] + 1),
                    previousRow[column - 1] + substitutionCost);
                minimumInRow = Math.Min(minimumInRow, currentRow[column]);
            }

            if (minimumInRow > maxDistance)
            {
                return maxDistance + 1;
            }

            (previousRow, currentRow) = (currentRow, previousRow);
        }

        return previousRow[target.Length];
    }

    private static int GetApproximateSearchDistance(string normalizedQuery, string normalizedNoiseAwareQuery, string candidateText, int maxDistance)
    {
        string normalizedCandidate = candidateText.ToUpper(CultureInfo.CurrentCulture);
        int rawDistance = GetBoundedEditDistance(normalizedQuery, normalizedCandidate, maxDistance);
        if (rawDistance <= maxDistance)
        {
            return rawDistance;
        }

        if (string.IsNullOrEmpty(normalizedNoiseAwareQuery))
        {
            return rawDistance;
        }

        string normalizedNoiseAwareCandidate = NormalizeOcrNoiseForApproximateComparison(candidateText);
        if (string.IsNullOrEmpty(normalizedNoiseAwareCandidate)
            || Math.Abs(normalizedNoiseAwareCandidate.Length - normalizedNoiseAwareQuery.Length) > maxDistance)
        {
            return rawDistance;
        }

        int noiseAwareDistance = GetBoundedEditDistance(normalizedNoiseAwareQuery, normalizedNoiseAwareCandidate, maxDistance);
        if (noiseAwareDistance <= maxDistance)
        {
            return noiseAwareDistance;
        }

        string normalizedConfusionAwareQuery = NormalizeOcrConfusionsForApproximateComparison(normalizedNoiseAwareQuery);
        string normalizedConfusionAwareCandidate = NormalizeOcrConfusionsForApproximateComparison(normalizedNoiseAwareCandidate);
        if (!string.IsNullOrEmpty(normalizedConfusionAwareQuery)
            && !string.IsNullOrEmpty(normalizedConfusionAwareCandidate)
            && Math.Abs(normalizedConfusionAwareCandidate.Length - normalizedConfusionAwareQuery.Length) <= maxDistance)
        {
            int confusionAwareDistance = GetBoundedEditDistance(normalizedConfusionAwareQuery, normalizedConfusionAwareCandidate, maxDistance);
            if (confusionAwareDistance <= maxDistance)
            {
                return confusionAwareDistance;
            }

            string trimmedConfusionAwareQuery = TrimIgnorableOcrEdgeCharacters(normalizedConfusionAwareQuery);
            string trimmedConfusionAwareCandidate = TrimIgnorableOcrEdgeCharacters(normalizedConfusionAwareCandidate);
            if (!string.IsNullOrEmpty(trimmedConfusionAwareQuery)
                && !string.IsNullOrEmpty(trimmedConfusionAwareCandidate)
                && Math.Abs(trimmedConfusionAwareCandidate.Length - trimmedConfusionAwareQuery.Length) <= maxDistance)
            {
                return GetBoundedEditDistance(trimmedConfusionAwareQuery, trimmedConfusionAwareCandidate, maxDistance);
            }
        }

        return noiseAwareDistance;
    }

    private void UpdateTopToolbarOpacity()
    {
        if (!isSearchHost
            || TopButtonsStackPanel.Visibility != Visibility.Visible
            || TopButtonsStackPanel.ActualWidth <= 0
            || TopButtonsStackPanel.ActualHeight <= 0)
        {
            TopButtonsStackPanel.Opacity = DefaultTopToolbarOpacity;
            return;
        }

        Rect toolbarBounds = TopButtonsStackPanel.TransformToAncestor(this)
            .TransformBounds(new Rect(0, 0, TopButtonsStackPanel.ActualWidth, TopButtonsStackPanel.ActualHeight));

        bool isOccludingAnyMatch = searchMatches.Any(match => toolbarBounds.IntersectsWith(match.Bounds));
        TopButtonsStackPanel.Opacity = isOccludingAnyMatch ? OccludingTopToolbarOpacity : DefaultTopToolbarOpacity;
    }

    private static string NormalizeOcrConfusionsForApproximateComparison(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        StringBuilder builder = new(input.Length);
        foreach (char character in input)
        {
            builder.Append(character switch
            {
                'I' or 'L' or '1' => '1',
                'O' or '0' or 'Q' => '0',
                'S' or '5' => '5',
                'B' or '8' => '8',
                'Z' or '2' => '2',
                _ => character,
            });
        }

        return builder.ToString()
            .Replace("RN", "M", StringComparison.Ordinal)
            .Replace("VV", "W", StringComparison.Ordinal)
            .Replace("CL", "D", StringComparison.Ordinal);
    }

    private static string TrimIgnorableOcrEdgeCharacters(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        int start = 0;
        int end = input.Length - 1;

        while (start <= end && OcrIgnorableEdgeCharacters.Contains(input[start]))
        {
            start++;
        }

        while (end >= start && OcrIgnorableEdgeCharacters.Contains(input[end]))
        {
            end--;
        }

        return start > end ? string.Empty : input.Substring(start, end - start + 1);
    }

    private bool CopyTextAndClose(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Clipboard.SetText exception: {ex}");
            return false;
        }

        WindowUtilities.CloseAllOCROverlays();
        PowerToysTelemetry.Log.WriteEvent(new PowerOCR.Telemetry.PowerOCRCaptureEvent());
        return true;
    }

    private string EnsureStartUpper(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var inputArray = input.ToCharArray();
        inputArray[0] = char.ToUpper(inputArray[0], CultureInfo.CurrentCulture);
        return new string(inputArray);
    }
}
