using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using DropShelf.Models;
using DropShelf.Services;
using DropShelf.Utils;

namespace DropShelf.Views;

public partial class MainWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    public ShelfModel Shelf { get; } = new();
    public bool IsDraggingOut { get; private set; }

    private Point? _dragStartPoint;
    private Point? _expandedItemDragPoint;
    private ShelfItem? _draggingIndividualItem;
    private UIElement? _dragCaptureElement;
    private bool _droppedBackOnSelf;
    private bool _isClosing;
    private Point _initialPhysicalPosition;

    public MainWindow(Point? initialPosition = null)
    {
        InitializeComponent();

        if (initialPosition.HasValue)
        {
            _initialPhysicalPosition = initialPosition.Value;
        }
        else
        {
            // Center around cursor
            var mousePos = System.Windows.Forms.Cursor.Position;
            _initialPhysicalPosition = new Point(mousePos.X, mousePos.Y);
        }

        Left = _initialPhysicalPosition.X - (Width / 2);
        Top = _initialPhysicalPosition.Y - (Height / 2);

        Shelf.Items.CollectionChanged += (s, e) => UpdateUI();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            var dipPoint = source.CompositionTarget.TransformFromDevice.Transform(_initialPhysicalPosition);
            Left = dipPoint.X - (Width / 2);
            Top = dipPoint.Y - (Height / 2);
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        DwmBackdropHelper.EnableWindows11FluentTheme(this);
        SoundService.PlaySpawn();
        UpdateUI();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        Shelf.IsPinned = !Shelf.IsPinned;
        PinButton.Foreground = Shelf.IsPinned ? new SolidColorBrush(Color.FromRgb(59, 130, 246)) : new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseWithFade();
    }

    public void CloseWithFade()
    {
        if (_isClosing) return;
        _isClosing = true;

        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180));
        anim.Completed += (s, e) => Close();
        BeginAnimation(OpacityProperty, anim);
    }

    #region Drag & Drop In (Add items to shelf)

    private void Border_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Text))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Border_DragOver(object sender, DragEventArgs e)
    {
        Border_DragEnter(sender, e);
    }

    private void Border_Drop(object sender, DragEventArgs e)
    {
        if (IsDraggingOut)
        {
            _droppedBackOnSelf = true;
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                foreach (var file in files)
                {
                    Shelf.AddItem(ShelfItem.FromFile(file));
                }
                e.Effects = DragDropEffects.Copy;
                SoundService.PlayDrop();
            }
        }
        else if (e.Data.GetDataPresent(DataFormats.Text))
        {
            if (e.Data.GetData(DataFormats.Text) is string text)
            {
                Shelf.AddItem(ShelfItem.FromText(text));
                e.Effects = DragDropEffects.Copy;
                SoundService.PlayDrop();
            }
        }
        e.Handled = true;
    }

    #endregion

    #region Drag Out (Drag items out of shelf)

    private void ClearPendingDragCapture()
    {
        _dragStartPoint = null;
        _expandedItemDragPoint = null;
        _draggingIndividualItem = null;

        var captured = _dragCaptureElement;
        _dragCaptureElement = null;
        if (captured != null && captured.IsMouseCaptured)
        {
            captured.ReleaseMouseCapture();
        }
    }

    private void DragSource_LostMouseCapture(object sender, MouseEventArgs e)
    {
        ClearPendingDragCapture();
    }

    private void CardsCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is UIElement el)
        {
            _dragStartPoint = e.GetPosition(this);
            _expandedItemDragPoint = null;
            _draggingIndividualItem = null;
            if (el.CaptureMouse())
            {
                _dragCaptureElement = el;
            }
            e.Handled = true;
        }
    }

    private void CardsCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_dragStartPoint.HasValue) return;

        var currentPoint = e.GetPosition(this);
        var diff = _dragStartPoint.Value - currentPoint;

        if (Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4)
        {
            ClearPendingDragCapture();
            ExecuteDragOut(Shelf.Items.ToList(), isMultiDrag: true);
        }
    }

    private void CardsCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            ClearPendingDragCapture();
            e.Handled = true;
        }
    }

    private void BottomPill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is UIElement el)
        {
            _dragStartPoint = e.GetPosition(this);
            _expandedItemDragPoint = null;
            _draggingIndividualItem = null;
            if (el.CaptureMouse())
            {
                _dragCaptureElement = el;
            }
            e.Handled = true;
        }
    }

    private void BottomPill_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        bool shouldToggleExpand = _dragStartPoint.HasValue;
        ClearPendingDragCapture();

        if (shouldToggleExpand)
        {
            // Click on the pill toggles between stacked and expanded views
            Shelf.IsExpanded = !Shelf.IsExpanded;
            UpdateUI();
        }
        e.Handled = true;
    }

    private void BottomPill_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_dragStartPoint.HasValue) return;

        var currentPoint = e.GetPosition(this);
        var diff = _dragStartPoint.Value - currentPoint;

        if (Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4)
        {
            ClearPendingDragCapture();
            ExecuteDragOut(Shelf.Items.ToList(), isMultiDrag: true);
        }
    }

    private void ExpandedItem_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is FrameworkElement el && el.Tag is ShelfItem item)
        {
            _dragStartPoint = null;
            _expandedItemDragPoint = e.GetPosition(this);
            _draggingIndividualItem = item;
            if (el.CaptureMouse())
            {
                _dragCaptureElement = el;
            }
            e.Handled = true;
        }
    }

    private void ExpandedItem_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_expandedItemDragPoint.HasValue || _draggingIndividualItem == null) return;

        var currentPoint = e.GetPosition(this);
        var diff = _expandedItemDragPoint.Value - currentPoint;

        if (Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4)
        {
            var itemToDrag = _draggingIndividualItem;
            ClearPendingDragCapture();
            ExecuteDragOut([itemToDrag], isMultiDrag: false);
        }
    }

    private void ExpandedItem_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            ClearPendingDragCapture();
            e.Handled = true;
        }
    }

    private bool IsCursorInsideWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
        {
            var cursorPos = System.Windows.Forms.Cursor.Position;
            return cursorPos.X >= rect.Left && cursorPos.X <= rect.Right &&
                   cursorPos.Y >= rect.Top && cursorPos.Y <= rect.Bottom;
        }

        return false;
    }

    private void ExecuteDragOut(IReadOnlyList<ShelfItem> itemsToDrag, bool isMultiDrag)
    {
        if (itemsToDrag.Count == 0 || IsDraggingOut) return;

        IsDraggingOut = true;
        _droppedBackOnSelf = false;
        MouseShakeDetector.Instance.IsDraggingFromShelf = true;
        MainContainer.Opacity = 0.55;

        DragDropEffects effects = DragDropEffects.None;
        try
        {
            effects = ShellDragHelper.StartDrag(this, itemsToDrag);
        }
        finally
        {
            MainContainer.Opacity = 1.0;
            IsDraggingOut = false;
            MouseShakeDetector.Instance.IsDraggingFromShelf = false;
        }

        if (_droppedBackOnSelf || IsCursorInsideWindow() || effects == DragDropEffects.None)
        {
            if (_droppedBackOnSelf)
            {
                SoundService.PlayDrop();
            }
            return;
        }

        if (isMultiDrag)
        {
            Shelf.Clear();
        }
        else
        {
            foreach (var item in itemsToDrag)
            {
                Shelf.RemoveItem(item.Id);
            }
        }

        if (Shelf.Items.Count == 0 && !Shelf.IsPinned)
        {
            CloseWithFade();
        }
    }

    private void RemoveItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Guid id)
        {
            Shelf.RemoveItem(id);
            if (Shelf.Items.Count == 0 && !Shelf.IsPinned)
            {
                CloseWithFade();
            }
        }
    }

    #endregion

    #region UI Rendering

    private void UpdateUI()
    {
        bool hasItems = Shelf.Items.Count > 0;

        EmptyStatePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        BottomPill.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        ItemCountTextBlock.Text = Shelf.ItemCountText;
        ExpandChevronTextBlock.Text = Shelf.IsExpanded ? " ▲" : " ▼";

        if (!hasItems)
        {
            CardsCanvas.Visibility = Visibility.Collapsed;
            ExpandedScrollViewer.Visibility = Visibility.Collapsed;
            CardsCanvas.Children.Clear();
            AnimateWindowSize(220, 250);
            return;
        }

        if (Shelf.IsExpanded)
        {
            CardsCanvas.Visibility = Visibility.Collapsed;
            ExpandedScrollViewer.Visibility = Visibility.Visible;
            ExpandedItemsControl.ItemsSource = null;
            ExpandedItemsControl.ItemsSource = Shelf.Items;
            AnimateWindowSize(320, 340);
        }
        else
        {
            ExpandedScrollViewer.Visibility = Visibility.Collapsed;
            CardsCanvas.Visibility = Visibility.Visible;
            RenderStackedCards();
            AnimateWindowSize(220, 250);
        }
    }

    private void AnimateWindowSize(double targetWidth, double targetHeight)
    {
        if (Math.Abs(Width - targetWidth) < 1 && Math.Abs(Height - targetHeight) < 1) return;

        var duration = TimeSpan.FromMilliseconds(180);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
    }

    private void RenderStackedCards()
    {
        CardsCanvas.Children.Clear();

        var displayItems = Shelf.Items.Take(3).Reverse().ToList();
        int total = displayItems.Count;

        for (int i = 0; i < total; i++)
        {
            var item = displayItems[i];
            bool isTop = (i == total - 1);

            double rotation = isTop ? 0.0 : (i == 0 ? -6.0 : 6.0);
            double offsetX = isTop ? 0.0 : (i == 0 ? -4.0 : 4.0);
            double offsetY = isTop ? 0.0 : -4.0;

            var card = CreateCardElement(item, isTop);
            var transformGroup = new TransformGroup();
            transformGroup.Children.Add(new RotateTransform(rotation, 55, 55));
            transformGroup.Children.Add(new TranslateTransform(offsetX + 15, offsetY + 15));
            card.RenderTransform = transformGroup;

            CardsCanvas.Children.Add(card);
        }
    }

    private Border CreateCardElement(ShelfItem item, bool isTop)
    {
        var border = new Border
        {
            Width = 110,
            Height = 110,
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x27, 0x27, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };

        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });

        // Thumbnail / Icon
        var iconTextBlock = new TextBlock
        {
            Text = item.IconEmoji,
            FontSize = 32,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(iconTextBlock, 0);
        grid.Children.Add(iconTextBlock);

        // Filename label
        var nameTextBlock = new TextBlock
        {
            Text = item.Name,
            FontSize = 10,
            FontWeight = FontWeights.Medium,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(nameTextBlock, 1);
        grid.Children.Add(nameTextBlock);

        border.Child = grid;
        return border;
    }

    #endregion

    #region Action Menu

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        var contextMenu = new ContextMenu();

        var copyAll = new MenuItem { Header = "Copy All to Clipboard" };
        copyAll.Click += (s, args) =>
        {
            var files = Shelf.Items.Where(i => !string.IsNullOrEmpty(i.FilePath)).Select(i => i.FilePath!).ToArray();
            if (files.Length > 0)
            {
                var sc = new System.Collections.Specialized.StringCollection();
                sc.AddRange(files);
                Clipboard.SetFileDropList(sc);
                SoundService.PlayDrop();
            }
        };
        contextMenu.Items.Add(copyAll);

        var zipItem = new MenuItem { Header = "Compress to Zip" };
        zipItem.Click += (s, args) =>
        {
            var temp = Path.GetTempPath();
            var zipPath = QuickActionService.CreateZipFromItems(Shelf.Items, temp);
            if (zipPath != null)
            {
                Shelf.Clear();
                Shelf.AddItem(ShelfItem.FromFile(zipPath));
                SoundService.PlayDrop();
            }
        };
        contextMenu.Items.Add(zipItem);

        // OCR if image present
        if (Shelf.Items.Any(i => i.IsImage))
        {
            var ocrItem = new MenuItem { Header = "Extract Text (OCR) to Clipboard" };
            ocrItem.Click += async (s, args) =>
            {
                var firstImg = Shelf.Items.FirstOrDefault(i => i.IsImage);
                if (firstImg?.FilePath != null)
                {
                    var text = await QuickActionService.ExtractTextFromImageAsync(firstImg.FilePath);
                    if (!string.IsNullOrEmpty(text))
                    {
                        Clipboard.SetText(text);
                        SoundService.PlayDrop();
                    }
                }
            };
            contextMenu.Items.Add(ocrItem);
        }

        contextMenu.Items.Add(new Separator());

        var settingsItem = new MenuItem { Header = "Settings..." };
        settingsItem.Click += (s, args) => App.ShowSettingsWindow();
        contextMenu.Items.Add(settingsItem);

        var clearItem = new MenuItem { Header = "Clear Shelf" };
        clearItem.Click += (s, args) => Shelf.Clear();
        contextMenu.Items.Add(clearItem);

        contextMenu.IsOpen = true;
    }

    #endregion
}
