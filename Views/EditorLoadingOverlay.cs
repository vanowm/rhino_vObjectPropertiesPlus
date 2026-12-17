using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace vObjectPropertiesPlus.Views;

// The adorner belongs to the scroll content, not the hidden editor. It never captures input.
internal sealed class EditorLoadingOverlay : Adorner
{
  private static readonly ConditionalWeakTable<FrameworkElement, EditorLoadingOverlay> Overlays = new();
  private readonly TextBlock _message = new() { Text = "Loading..." };
  private AdornerLayer? _layer;
  private ScrollViewer? _viewport;
  private bool _loading;

  private EditorLoadingOverlay(FrameworkElement editor) : base(editor)
  {
    IsHitTestVisible = false;
    AddVisualChild(_message);
    editor.Loaded += OnLoaded;
    editor.Unloaded += OnUnloaded;
    editor.IsVisibleChanged += OnVisibilityChanged;
  }

  internal static void Set(FrameworkElement editor, bool loading)
  {
    if (loading)
    {
      editor.IsHitTestVisible = false;
      editor.Opacity = 0;
      var pending = Overlays.GetValue(editor, element => new EditorLoadingOverlay(element));
      pending._loading = true;
      pending.Attach();
    }
    else if (Overlays.TryGetValue(editor, out var overlay))
    {
      overlay._loading = false;
      overlay.Detach();
      editor.ClearValue(IsHitTestVisibleProperty);
      editor.ClearValue(OpacityProperty);
    }
  }

  private void OnLoaded(object sender, RoutedEventArgs e) => Attach();
  private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
  {
    if (AdornedElement.IsVisible) Attach();
    else Detach();
  }

  private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();

  private void Attach()
  {
    if (!_loading || !AdornedElement.IsVisible || _layer != null ||
      AdornerLayer.GetAdornerLayer(AdornedElement) is not { } layer) return;
    _layer = layer;
    for (var node = VisualTreeHelper.GetParent(AdornedElement); node != null; node = VisualTreeHelper.GetParent(node))
      if (node is ScrollViewer viewer)
      {
        _viewport = viewer;
        _message.Foreground = viewer.Foreground;
        viewer.ScrollChanged += OnScroll;
        break;
      }
    layer.Add(this);
  }

  private void Detach()
  {
    if (_viewport != null) _viewport.ScrollChanged -= OnScroll;
    _viewport = null;
    _layer?.Remove(this);
    _layer = null;
  }

  private void OnScroll(object sender, ScrollChangedEventArgs e) => InvalidateArrange();
  protected override int VisualChildrenCount => 1;
  protected override Visual GetVisualChild(int index) => _message;
  protected override Size MeasureOverride(Size constraint)
  {
    _message.Measure(constraint);
    return AdornedElement.RenderSize;
  }

  protected override Size ArrangeOverride(Size size)
  {
    double top = 0, bottom = size.Height;
    if (_viewport != null && _viewport.IsAncestorOf(AdornedElement))
    {
      double y = AdornedElement.TranslatePoint(new Point(), _viewport).Y;
      top = Math.Max(0, -y);
      bottom = Math.Min(size.Height, _viewport.ActualHeight - y);
    }
    var text = _message.DesiredSize;
    double x = Math.Max(0, (size.Width - text.Width) / 2);
    double center = Math.Clamp((top + bottom - text.Height) / 2, 0, Math.Max(0, size.Height - text.Height));
    _message.Arrange(new Rect(x, center, text.Width, text.Height));
    return size;
  }
}
