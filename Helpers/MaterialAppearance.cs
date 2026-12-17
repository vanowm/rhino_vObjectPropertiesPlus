using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace vObjectPropertiesPlus.Helpers;

internal static class MaterialAppearance
{
  // Appearance defaults
  private static readonly Brush FallbackLinkedBrush = SystemColors.HotTrackBrush; // Use the system link color when vTools and its configurable material color are unavailable.
  internal const int SwatchSize = 12; // Square logical-pixel size, including a one-pixel border.
  private const double SwatchGap = 4; // Logical pixels between the swatch and material name.
  internal static Brush LinkedBrush()
  {
    if(VToolsApi.Current?.LinkedColor?.Invoke() is System.Drawing.Color color)
      return new SolidColorBrush(Color.FromArgb(color.A,color.R,color.G,color.B));
    return FallbackLinkedBrush;
  }
  internal sealed record PartMaterialChoice(string Name, string? CatalogDescription, int? SwatchArgb)
  {
    public bool IsLinked => CatalogDescription != null;
    public string Description => CatalogDescription ?? "Custom material";
    public Brush? Swatch { get; } = MakeSwatch(SwatchArgb);
    public Visibility SwatchVisibility => Swatch == null ? Visibility.Collapsed : Visibility.Visible;
    public override string ToString() => Name;
    public bool Equals(PartMaterialChoice? other) => other != null && Name == other.Name &&
      CatalogDescription == other.CatalogDescription && SwatchArgb == other.SwatchArgb;
    public override int GetHashCode() => HashCode.Combine(Name, CatalogDescription, SwatchArgb);

    private static Brush? MakeSwatch(int? argb)
    {
      if (argb is not { } value) return null;
      var color = System.Drawing.Color.FromArgb(value);
      var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
      brush.Freeze();
      return brush;
    }
  }

  internal sealed class SelectedMaterialSwatch : Eto.Forms.Drawable
  {
    private int? _argb;

    internal SelectedMaterialSwatch()
    {
      Width = Height = SwatchSize;
      Paint += (_, e) =>
      {
        if (_argb is not { } argb) return;
        var border = SystemColors.ControlDarkColor;
        var bounds = new Eto.Drawing.RectangleF(0.5f, 0.5f, SwatchSize - 1, SwatchSize - 1);
        e.Graphics.FillRectangle(Eto.Drawing.Color.FromArgb(argb), bounds);
        e.Graphics.DrawRectangle(Eto.Drawing.Color.FromArgb(border.R, border.G, border.B), bounds);
      };
    }

    internal int? Argb
    {
      get => _argb;
      set
      {
        if (_argb == value) return;
        _argb = value;
        Invalidate();
      }
    }
  }

  internal static void StylePartPicker(System.Windows.Controls.ComboBox combo)
  {
    var basis = combo.ItemContainerStyle ?? combo.TryFindResource(typeof(ComboBoxItem)) as Style;
    var style = new Style(typeof(ComboBoxItem), basis);
    style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(PartMaterialChoice.Description))));
    var linked = new DataTrigger { Binding = new Binding(nameof(PartMaterialChoice.IsLinked)), Value = true };
    linked.Setters.Add(new Setter(System.Windows.Controls.Control.FontWeightProperty, FontWeights.SemiBold));
    style.Triggers.Add(linked);
    var brush = LinkedBrush();
    foreach (bool selected in new[] { false, true })
    {
      var tint = new MultiDataTrigger();
      tint.Conditions.Add(new Condition(new Binding(nameof(PartMaterialChoice.IsLinked)), true));
      tint.Conditions.Add(new Condition(new Binding(nameof(ComboBoxItem.IsHighlighted)) { RelativeSource = RelativeSource.Self }, false));
      tint.Conditions.Add(new Condition(new Binding(nameof(ComboBoxItem.IsSelected)) { RelativeSource = RelativeSource.Self }, selected));
      if (selected)
        tint.Conditions.Add(new Condition(new Binding { Path = new PropertyPath(System.Windows.Controls.Primitives.Selector.IsSelectionActiveProperty),
          RelativeSource = RelativeSource.Self }, false));
      tint.Setters.Add(new Setter(System.Windows.Controls.Control.ForegroundProperty, brush));
      style.Triggers.Add(tint);
    }
    combo.ItemContainerStyle = style;

    var row = new FrameworkElementFactory(typeof(DockPanel));
    var swatch = new FrameworkElementFactory(typeof(Border));
    swatch.SetValue(FrameworkElement.WidthProperty, (double)SwatchSize);
    swatch.SetValue(FrameworkElement.HeightProperty, (double)SwatchSize);
    swatch.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, SwatchGap, 0));
    swatch.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
    swatch.SetValue(Border.BorderBrushProperty, SystemColors.ControlDarkBrush);
    swatch.SetValue(Border.BorderThicknessProperty, new Thickness(1));
    swatch.SetBinding(Border.BackgroundProperty, new Binding(nameof(PartMaterialChoice.Swatch)));
    swatch.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(PartMaterialChoice.SwatchVisibility)));
    row.AppendChild(swatch);
    var text = new FrameworkElementFactory(typeof(TextBlock));
    text.SetBinding(TextBlock.TextProperty, new Binding(nameof(PartMaterialChoice.Name)));
    row.AppendChild(text);
    // Keep native editable text/search while giving the popup immutable, data-bound rows.
    combo.SetCurrentValue(ItemsControl.DisplayMemberPathProperty, string.Empty);
    TextSearch.SetTextPath(combo, nameof(PartMaterialChoice.Name));
    combo.ItemTemplate = new DataTemplate { VisualTree = row };
  }
  internal static Eto.Forms.Button? TryCreateManagerButton(Action open)
  {
    try
    {
      return VToolsApi.Current?.ManagerButton?.Invoke(open);
    }
    catch(Exception ex)
    {
      Log.Write("PartData",$"Shared material manager button unavailable: {ex.GetBaseException().Message}");
      return null;
    }
  }
  internal static void Grid(Eto.Forms.Control control,int column,Func<object?,bool> linked)
  {
    void Install()
    {
      if(control.ControlObject is not DataGrid grid||column<0||column>=grid.Columns.Count)return;
      var cell=grid.Columns[column];
      var style=new Style(typeof(DataGridCell),cell.CellStyle??grid.CellStyle??grid.TryFindResource(typeof(DataGridCell)) as Style);
      var identity=new DataTrigger {Binding=new Binding {Converter=new CatalogConverter(linked)},Value=true};
      identity.Setters.Add(new Setter(System.Windows.Controls.Control.FontWeightProperty,FontWeights.SemiBold));style.Triggers.Add(identity);
      var color=new MultiDataTrigger();
      color.Conditions.Add(new Condition(new Binding {Converter=new CatalogConverter(linked)},true));
      color.Conditions.Add(new Condition(new Binding("IsSelected"){RelativeSource=RelativeSource.Self},false));
      color.Setters.Add(new Setter(System.Windows.Controls.Control.ForegroundProperty,LinkedBrush()));style.Triggers.Add(color);
      var inactive=new MultiDataTrigger();inactive.Conditions.Add(new Condition(new Binding {Converter=new CatalogConverter(linked)},true));
      inactive.Conditions.Add(new Condition(new Binding("IsSelected"){RelativeSource=RelativeSource.Self},true));
      inactive.Conditions.Add(new Condition(new Binding {Path=new PropertyPath(System.Windows.Controls.Primitives.Selector.IsSelectionActiveProperty),RelativeSource=RelativeSource.Self},false));
      inactive.Setters.Add(new Setter(System.Windows.Controls.Control.ForegroundProperty,LinkedBrush()));style.Triggers.Add(inactive);
      cell.CellStyle=style;
    }
    control.Load+=(_,_)=>Install();Install();
  }
  private sealed class CatalogConverter(Func<object?,bool> read) : IValueConverter
  {
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>read(value);
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>Binding.DoNothing;
  }
}
