using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using vObjectPropertiesPlus.Helpers;
using Environment = System.Environment;

namespace vObjectPropertiesPlus.Views;

internal sealed class NestTableSummaryControl : Panel
{
  private const bool DefaultRulerTicks = true;
  private const bool DefaultRulerSizes = true;
  private const bool DefaultRulerGrid = false;
  private const bool DefaultRulerCursor = true;
  private const bool DefaultRulerInches = true;
  private const bool DefaultRulerFeet = true;
  private const bool DefaultRulerYards = true;
  private const int RulerColumnGap = 8; // Logical pixels between checkbox columns.
  private const int RulerRowGap = 2; // Logical pixels between checkbox rows.
  private const int TableNameColumnIndex = 0;
  private const int MaximumTableSettingsCharacters = 65536; // Maximum JSON characters inspected for a table's saved material identity; larger or invalid metadata is not highlighted.
  internal sealed record TableMetric(Guid Id, string Name, string Material, double? Yards, long? Parts)
  { internal bool IsPatternSmith {get;init;} }
  internal sealed record DisplayRow(string Table, string Parts, string Yards, bool Summary, Guid Id = default)
  { internal bool IsPatternSmith {get;init;} }
  private readonly TreeGridView _tree;
  private int _beginRenameRow = -1;
  private readonly Image? _editIcon;
  private readonly GridColumn _editColumn;
  private readonly Button _editAllButton;
  private readonly Button _plotOptions = new() { Text = "Plot / Cut...", Height = 22, Visible = false,
    ToolTip = "Edit PatternSmith overrides for the selected table rows, or all listed tables if no row is selected" };
  private readonly Label _editError = new() { Visible = false, Wrap = WrapMode.Word, TextColor = Color.FromArgb(175, 40, 35) };
  private Func<RhinoDoc, Guid[], bool>? _editPlacedTables;
  private Action<RhinoDoc, Guid, string>? _renamePlacedTable;
  private Action<RhinoDoc, Guid[], Window>? _editTablePlotOptions;
  private VToolsApi? _boundTableEditor;
  private Func<double, CultureInfo, string?>? _formatTableYards;
  private System.Reflection.EventInfo? _yardageDisplayChanged;
  private TreeGridItem _treeRoot = new();
  private readonly HashSet<string> _collapsedMaterials = new(StringComparer.OrdinalIgnoreCase);
  private readonly TableHighlightConduit _tableHighlight = new();
  private readonly Dictionary<Guid, RhinoObject> _tableBorders = new();
  private readonly CheckBox _rulerTicks, _rulerSizes, _rulerGrid, _rulerCursor, _rulerInches, _rulerFeet, _rulerYards;
  private readonly CheckBox _cursorOrthoLines = new() { Text = "Ortho lines", Visible = false,
    ToolTip = "Show table-aligned cursor guides inside the material boundary" };
  private readonly StackLayout _rulerOptions = new() { Visible = false, Spacing = RulerRowGap };
  private readonly CheckBox[] _legacyRulerChecks;
  private CheckBox[] _rulerChecks = [];
  private int[] _rulerCheckWidths = [];
  private int _rulerColumnCount = -1;
  private sealed record TableDisplayField(string Key, string Label, int Row, string Tip, bool? Value, bool Enabled, string[]? StateLabels);
  private readonly Dictionary<string, CheckBox> _tableDisplayControls = new(StringComparer.Ordinal);
  private readonly Dictionary<string, bool?> _tableDisplayValues = new(StringComparer.Ordinal);
  private string _tableDisplaySchema = "";
  private Func<string>? _getTableDisplay;
  private Action<string, bool?>? _setTableDisplay;
  private EventInfo? _tableDisplayChanged;
  private Func<bool?[]>? _getRulerOptions;
  private Action<bool, bool, bool, bool, bool, bool?, bool, bool>? _setRulerOptions;
  private Func<bool>? _getCursorOrthoLines;
  private Action<bool>? _setCursorOrthoLines;
  private System.Reflection.EventInfo? _cursorOrthoLinesChanged;
  private bool _syncingRulers;
  private readonly bool _legacyRulerPreferences;
  private RhinoDoc? _doc;
  internal event Action<RhinoDoc>? RefreshRequested;
  private SelectionKey? _signature;
  private bool _dirty = true;
  private bool _started;
  private bool _active = true;
  private bool _updating;
  private readonly HashSet<int> _trackedGroups = new();

  internal NestTableSummaryControl(int height, Image? editIcon = null)
  {
    _legacyRulerPreferences = vObjectPropertiesPlusPlugIn.Instance.Settings.Keys.Any(key => key.StartsWith("NestTables.Ruler", StringComparison.Ordinal));
    _editIcon = editIcon;
    _editAllButton = new Button { Text = "Edit All", Image = editIcon, Height = 22,
      ToolTip = "Edit all listed tables in vNest", Visible = false };
    _editAllButton.Click += (_, _) => EditTables(null);
    _plotOptions.Click += (_, _) => EditPlotOptions();
    _rulerTicks = RulerToggle("Ticks", "NestTables.RulerTicks", DefaultRulerTicks);
    _rulerSizes = RulerToggle("Sizes", "NestTables.RulerSizes", DefaultRulerSizes);
    _rulerGrid = RulerGridToggle();
    _rulerCursor = RulerToggle("Cursor", "NestTables.RulerCursor", DefaultRulerCursor);
    _rulerCursor.ToolTip = "Show cursor-position arrows and coordinates around the table";
    _cursorOrthoLines.CheckedChanged += (_, _) =>
    {
      if (_syncingRulers || _setCursorOrthoLines == null) return;
      try { _setCursorOrthoLines(_cursorOrthoLines.Checked == true); }
      catch (Exception ex)
      {
        Log.Write("NestTables", $"Cannot save cursor ortho lines: {ex.Message}");
        UpdateTableRulers();
      }
    };
    _rulerInches = RulerToggle("Inches", "NestTables.RulerInches", DefaultRulerInches);
    _rulerFeet = RulerToggle("Feet", "NestTables.RulerFeet", DefaultRulerFeet);
    _rulerYards = RulerToggle("Yards", "NestTables.RulerYards", DefaultRulerYards);
    _legacyRulerChecks = [_rulerTicks, _rulerGrid, _rulerSizes, _rulerCursor, _rulerInches, _rulerFeet, _rulerYards, _cursorOrthoLines];
    _rulerOptions.SizeChanged += (_, _) => ArrangeRulerChecks();
    _tree = new TreeGridView { Height = height, Width = 10, ShowHeader = true,
      AllowMultipleSelection = true, AllowEmptySelection = true, GridLines = GridLines.Horizontal };
    _tree.LoadComplete += (_, _) =>
    {
      if (_tree.ControlObject is not System.Windows.Controls.DataGrid native) return;
      var border = (native.Foreground ?? System.Windows.SystemColors.ControlTextBrush).Clone();
      border.Opacity = 0.14;
      native.HorizontalGridLinesBrush = border;
    };
    _tree.Columns.Add(new GridColumn { HeaderText = "Table", Width = 96, Editable = true,
      DataCell = new TextBoxCell(TableNameColumnIndex) });
    _tree.Columns.Add(new GridColumn { HeaderText = "Parts", Width = 38, DataCell = new TextBoxCell(1) });
    _tree.Columns.Add(new GridColumn { HeaderText = "Yards", Width = 56, Expand = true, DataCell = new TextBoxCell(2) });
    var editCell = new CustomCell
    {
      CreateCell = _ => NewEditButton(),
      ConfigureCell = (e, control) =>
      {
        if (control is not Button button) return;
        button.Tag = e.Item is TreeGridItem item ? item.Tag : null;
        button.Enabled = _started && _editPlacedTables != null && button.Tag is DisplayRow;
        button.ToolTip = button.Tag is DisplayRow row
          ? row.Summary ? $"Edit all {row.Table} tables in vNest" : $"Edit {row.Table} in vNest"
          : "Edit table in vNest";
      }
    };
    _editColumn = new GridColumn { HeaderText = "", Width = 26, DataCell = editCell, Visible = false };
    _tree.Columns.Add(_editColumn);
    if (_tree.ControlObject is System.Windows.Controls.DataGrid nativeGrid)
    {
      // Leave clicks and double-clicks to selection and vNest; only Rename or F2 can start editing.
      nativeGrid.BeginningEdit += (_, e) => e.Cancel = _beginRenameRow < 0 ||
        e.Row.GetIndex() != _beginRenameRow || e.Column != nativeGrid.Columns[TableNameColumnIndex];
    }
    _tree.CellEdited += (_, e) =>
    {
      if (e.Column != TableNameColumnIndex || e.Item is not TreeGridItem item ||
        IndividualTable(item) is not { } row || _doc is not { } doc) return;
      string value = (item.GetValue(TableNameColumnIndex) as string ?? "").Trim();
      var root = _treeRoot;
      Application.Instance.AsyncInvoke(() => CommitTableRename(doc, root, item, row, value));
    };
    MaterialAppearance.Grid(_tree,0,item=>item is TreeGridItem {Tag:DisplayRow {Summary:true,IsPatternSmith:true}});
    _tree.SelectedItemsChanged += (_, _) => UpdateTableHighlight();
    _tree.Expanded += (_, e) => SetMaterialExpanded(e.Item, true);
    _tree.Collapsed += (_, e) => SetMaterialExpanded(e.Item, false);
    _tree.CellDoubleClick += (_, e) =>
    {
      if (_tree.IsEditing || (e.Buttons & MouseButtons.Primary) == 0 || ReferenceEquals(e.GridColumn, _editColumn) ||
        _editPlacedTables == null || IndividualTable(e.Item) is not { } row) return;
      e.Handled = true;
      uint? serial = _doc?.RuntimeSerialNumber;
      Application.Instance.AsyncInvoke(() => { if (_doc?.RuntimeSerialNumber == serial) EditTables(row); });
    };
    var rename = new ButtonMenuItem { Text = "Rename" };
    rename.Click += (_, _) => Application.Instance.AsyncInvoke(BeginTableRename);
    _tree.KeyDown += (_, e) =>
    {
      if (e.Key != Keys.F2 || !CanRenameTable(SelectedTableForRename())) return;
      e.Handled = true;
      BeginTableRename();
    };
    var copy = new ButtonMenuItem { Text = "Copy" };
    copy.Click += (_, _) => Clipboard.Instance.Text = string.Join(Environment.NewLine,
      _tree.SelectedItems.OfType<TreeGridItem>().Select(item => item.Tag).OfType<DisplayRow>()
        .Select(row => row.Table + "\t" + row.Parts + "\t" + row.Yards));
    var menu = new ContextMenu { Items = { rename, copy } };
    menu.Opening += (_, _) => rename.Enabled = CanRenameTable(SelectedTableForRename());
    _tree.ContextMenu = menu;
    Content = new StackLayout { Padding = new Padding(10, 2, 6, 2), Spacing = 3,
      HorizontalContentAlignment = HorizontalAlignment.Stretch, Items =
      { new StackLayout { Orientation = Orientation.Horizontal, HorizontalContentAlignment = HorizontalAlignment.Right,
          Spacing = 4, Items = { _plotOptions, _editAllButton } }, _rulerOptions, _tree, _editError } };
  }

  private Button NewEditButton()
  {
    var button = new Button { Image = _editIcon, Width = 23, Height = 20, ToolTip = "Edit table in vNest" };
    if (_editIcon == null) button.Text = "...";
    button.Click += (_, _) => { if (button.Tag is DisplayRow row) EditTables(row); };
    return button;
  }

  private void UpdateEditAvailability()
  {
    if (_started && _boundTableEditor == null)
    {
      try
      {
        if (VToolsApi.Current is { } tools)
        {
          _editPlacedTables = tools.EditTables;
          _renamePlacedTable = tools.RenameTable;
          _editTablePlotOptions = tools.EditPlotOptions;
          _boundTableEditor = tools;
          if (_formatTableYards == null) BindYardageDisplay(tools);
        }
      }
      catch (Exception ex) { Log.Write("NestTables", $"vNest table editor unavailable: {ex.Message}"); }
    }
    bool available = _editPlacedTables != null;
    _editColumn.Visible = _editAllButton.Visible = available;
    _editAllButton.Enabled = available && _started && HasTables && _doc != null && RhinoApp.InCommand == 0;
    _plotOptions.Visible = _editTablePlotOptions != null;
    _plotOptions.Enabled = _editTablePlotOptions != null && _started && HasTables && _doc != null && RhinoApp.InCommand == 0;
  }

  private void BindYardageDisplay(VToolsApi tools)
  {
    if (tools.FormatYards is not { } format || tools.YardageChanged is not { } changed) return;
    try
    {
      changed.AddEventHandler(null, (Action)OnYardageDisplayChanged);
      _formatTableYards = format;
      _yardageDisplayChanged = changed;
      OnYardageDisplayChanged();
    }
    catch (Exception ex) { Log.Write("NestTables", $"vNest yardage display unavailable: {ex.Message}"); }
  }

  private void OnYardageDisplayChanged()
  {
    if (!HasTables) return;
    _dirty = true;
    QueueRefresh();
  }

  internal static IEnumerable<Guid> TableIdsForEdit(TreeGridItem root, DisplayRow? scope)
  {
    var materials = root.Children.OfType<TreeGridItem>();
    if (scope == null) return SelectedTableIds(materials);
    if (scope.Summary)
      return SelectedTableIds(materials.Where(item => item.Tag is DisplayRow row
        && row.Table.Equals(scope.Table, StringComparison.OrdinalIgnoreCase)));
    return SelectedTableIds(materials.SelectMany(item => item.Children.OfType<TreeGridItem>())
      .Where(item => item.Tag is DisplayRow row && row.Id == scope.Id));
  }

  private void EditTables(DisplayRow? scope)
  {
    if (!_started || _updating || _doc == null || RhinoApp.InCommand > 0) return;
    _editError.Visible = false;
    try
    {
      UpdateEditAvailability();
      var borders = TableIdsForEdit(_treeRoot, scope).Where(_tableBorders.ContainsKey)
        .Select(id => _tableBorders[id]).Where(border => !border.IsDeleted).Select(border => border.Id).Distinct().ToArray();
      if (borders.Length == 0) return;
      if (_editPlacedTables == null || !_editPlacedTables(_doc, borders))
        throw new InvalidOperationException("vNest could not open these tables. Finish any active nesting operation and check that the tables contain editable grouped parts.");
    }
    catch (Exception ex)
    {
      Log.Write("NestTables", $"Could not edit tables: {ex.Message}");
      _editError.Text = ex.Message;
      _editError.Visible = true;
    }
  }

  internal static DisplayRow? IndividualTable(object? item) =>
    item is TreeGridItem { Tag: DisplayRow { Summary: false } row } ? row : null;

  private DisplayRow? SelectedTableForRename()
  {
    var items = _tree.SelectedItems.Take(2).ToArray();
    return items.Length == 1 ? IndividualTable(items[0]) : null;
  }

  private bool CanRenameTable(DisplayRow? table) => table != null && _started && !_updating &&
    _doc != null && _renamePlacedTable != null && RhinoApp.InCommand == 0 &&
    _tableBorders.TryGetValue(table.Id, out var border) && !border.IsDeleted && !border.IsReference;

  private void BeginTableRename()
  {
    if (_tree.IsEditing || !CanRenameTable(SelectedTableForRename())) return;
    int rowIndex = _tree.SelectedRows.DefaultIfEmpty(-1).First();
    if (rowIndex < 0) return;
    _editError.Visible = false;
    _tree.Focus();
    _beginRenameRow = rowIndex;
    try { _tree.BeginEdit(rowIndex, TableNameColumnIndex); }
    finally { _beginRenameRow = -1; }
  }

  private void CommitTableRename(RhinoDoc doc, TreeGridItem root, TreeGridItem item, DisplayRow table, string value)
  {
    void RestoreName()
    {
      if (!ReferenceEquals(root, _treeRoot) || Equals(item.GetValue(TableNameColumnIndex), table.Table)) return;
      item.SetValue(TableNameColumnIndex, table.Table);
      var selectedRows = _tree.SelectedRows.ToArray();
      _updating = true;
      try
      {
        _tree.ReloadItem(item, false);
        _tree.SelectedRows = selectedRows;
      }
      finally { _updating = false; }
    }

    if (string.IsNullOrEmpty(value) || string.Equals(value, table.Table, StringComparison.Ordinal) ||
      _doc?.RuntimeSerialNumber != doc.RuntimeSerialNumber || !CanRenameTable(table))
    {
      RestoreName();
      return;
    }
    try
    {
      _renamePlacedTable?.Invoke(doc, _tableBorders[table.Id].Id, value);
      _dirty = true;
      QueueRefresh();
    }
    catch (Exception ex)
    {
      RestoreName();
      Log.Write("NestTables", $"Could not rename table: {ex.Message}");
      _editError.Text = ex.Message;
      _editError.Visible = true;
    }
  }

  private void EditPlotOptions()
  {
    if (!_started || _updating || _doc is not {} doc || RhinoApp.InCommand != 0 || _editTablePlotOptions == null) return;
    _editError.Visible = false;
    try
    {
      var selected = _tree.SelectedItems.OfType<TreeGridItem>().ToArray();
      var targets = selected.Length == 0 ? TableIdsForEdit(_treeRoot, null) : SelectedTableIds(selected);
      var borders = targets.Where(_tableBorders.ContainsKey).Select(id => _tableBorders[id].Id).Distinct()
        .Where(id => doc.Objects.FindId(id) is { IsDeleted: false, IsReference: false }).ToArray();
      if (borders.Length == 0) throw new InvalidOperationException("No editable placed tables are available for Plot / Cut.");
      _editTablePlotOptions(doc, borders, Rhino.UI.RhinoEtoApp.MainWindowForDocument(doc));
    }
    catch (Exception ex)
    {
      Log.Write("NestTables", $"Could not edit table plot options: {ex.Message}");
      _editError.Text = ex.Message;
      _editError.Visible = true;
    }
  }

  private CheckBox RulerToggle(string label, string key, bool fallback)
  {
    bool value = fallback;
    try { value = vObjectPropertiesPlusPlugIn.Instance.Settings.GetBool(key, fallback); }
    catch (Exception ex) { Log.Write("NestTables", $"Cannot read ruler setting: {ex.Message}"); }
    var toggle = new CheckBox { Text = label, Checked = value };
    toggle.CheckedChanged += (_, _) =>
    {
      if (!_syncingRulers) SaveTableRulerOptions();
    };
    return toggle;
  }

  private CheckBox RulerGridToggle()
  {
    bool? state = DefaultRulerGrid ? null : false;
    try
    {
      var settings = vObjectPropertiesPlusPlugIn.Instance.Settings;
      state = settings.GetString("NestTables.RulerGridMode", "") switch
      {
        "Off" => false,
        "3Feet" => null,
        "4Feet" => true,
        _ => settings.GetBool("NestTables.RulerGrid", DefaultRulerGrid) ? null : false
      };
    }
    catch (Exception ex) { Log.Write("NestTables", $"Cannot read grid setting: {ex.Message}"); }
    string Label() => state == false ? "Grid: Off" : state == null ? "Grid: yards" : "Grid: sections";
    var toggle = new CheckBox { ThreeState = true, Checked = state, Text = Label(),
      ToolTip = "Off; primary grid; or alternate grid. Spacing and first-line offset are configured in vSettings. Not exported." };
    ReserveRulerCaptionWidth(toggle, ["Grid: Off", "Grid: yards", "Grid: sections"]);
    bool cycling = false;
    toggle.CheckedChanged += (_, _) =>
    {
      if (_syncingRulers) { state = toggle.Checked; toggle.Text = Label(); return; }
      if (cycling) return;
      cycling = true;
      try
      {
        state = state == false ? null : state == null ? true : false;
        toggle.Checked = state;
        toggle.Text = Label();
      }
      catch (Exception ex) { Log.Write("NestTables", $"Cannot save grid setting: {ex.Message}"); }
      finally { cycling = false; }
      SaveTableRulerOptions();
    };
    return toggle;
  }

  private static void ReserveRulerCaptionWidth(CheckBox check, string[] captions)
  {
    int width = 0;
    foreach (string caption in captions)
    {
      // Eto can reuse a checkbox's measurement after its caption changes.
      using var probe = new CheckBox { Text = caption, ThreeState = check.ThreeState, Font = check.Font };
      width = Math.Max(width, (int)Math.Ceiling(probe.GetPreferredSize().Width));
    }
    check.Width = width;
  }

  private void ShowRulerChecks(CheckBox[] checks)
  {
    if (!_rulerChecks.SequenceEqual(checks))
    {
      _rulerChecks = checks;
      _rulerCheckWidths = checks.Select(check => Math.Max(check.Width, (int)Math.Ceiling(check.GetPreferredSize().Width))).ToArray();
      _rulerColumnCount = -1;
    }
    ArrangeRulerChecks();
  }

  private void ArrangeRulerChecks()
  {
    int room = _rulerOptions.ControlObject is System.Windows.FrameworkElement native
      ? (int)native.ActualWidth : _rulerOptions.ClientSize.Width;
    int columns = _rulerChecks.Length;
    int[] widths = [];
    while (columns > 0)
    {
      widths = new int[columns];
      for (int i = 0; i < _rulerCheckWidths.Length; ++i)
        widths[i % columns] = Math.Max(widths[i % columns], _rulerCheckWidths[i]);
      if (columns == 1 || widths.Sum() + (columns - 1) * RulerColumnGap <= room) break;
      --columns;
    }
    if (columns == _rulerColumnCount) return;
    _rulerColumnCount = columns;
    foreach (var item in _rulerOptions.Items)
      if (item.Control is StackLayout oldRow)
        foreach (var entry in oldRow.Items)
          if (entry.Control is Panel cell) cell.Content = null;
    _rulerOptions.Items.Clear();

    for (int offset = 0; offset < _rulerChecks.Length; offset += columns)
    {
      var row = new StackLayout { Orientation = Orientation.Horizontal, Spacing = RulerColumnGap,
        VerticalContentAlignment = VerticalAlignment.Center };
      for (int column = 0; column < columns && offset + column < _rulerChecks.Length; ++column)
        row.Items.Add(new Panel { Width = widths[column], Content = _rulerChecks[offset + column] });
      _rulerOptions.Items.Add(row);
    }
  }

  private bool EnsureTableRulerOptions()
  {
    if (_getTableDisplay != null || _getRulerOptions != null && _setRulerOptions != null) return true;
    try
    {
      if (VToolsApi.Current is not { } tools) return false;
      if (tools.Rulers is { } read && tools.SetRulers is { } set)
      {
        if (_legacyRulerPreferences)
          set(_rulerTicks.Checked == true, _rulerSizes.Checked == true, _rulerInches.Checked == true,
            _rulerFeet.Checked == true, _rulerYards.Checked == true, _rulerGrid.Checked, _rulerCursor.Checked == true, true);
        _getRulerOptions = read;
        _setRulerOptions = set;
      }
      if (BindTableDisplayCatalog(tools)) return true;
      if (_getRulerOptions == null) return false;
      BindCursorOrthoLines(tools);
      return true;
    }
    catch (Exception ex)
    {
      _getRulerOptions = null;
      _setRulerOptions = null;
      Log.Write("NestTables", $"vNest table rulers unavailable: {ex.Message}");
      return false;
    }
  }

  private bool BindTableDisplayCatalog(VToolsApi tools)
  {
    if (tools.TableDisplay is not { } get || tools.SetTableDisplay is not { } set ||
      tools.DisplayChanged is not { } changed) return false;
    changed.AddEventHandler(null, (Action)OnTableDisplayChanged);
    _tableDisplayChanged = changed;
    _getTableDisplay = get;
    _setTableDisplay = set;
    return true;
  }

  private void OnTableDisplayChanged()
  {
    if (_started && HasTables && !_syncingRulers) UpdateTableRulers();
  }

  private void RenderTableDisplayCatalog()
  {
    var fields = JsonSerializer.Deserialize<TableDisplayField[]>(_getTableDisplay!()) ?? [];
    var schema = string.Join("\n", fields.Select(field => $"{field.Key}|{field.Label}|{field.Row}|{field.Tip}|{string.Join("|", field.StateLabels ?? [])}"));
    bool syncing = _syncingRulers;
    _syncingRulers = true;
    try
    {
      if (schema != _tableDisplaySchema)
      {
        _tableDisplayControls.Clear();
        _tableDisplayValues.Clear();
        foreach (var field in fields.OrderBy(field => field.Row))
        {
          var control = new CheckBox { Text = field.Label, ToolTip = field.Tip, ThreeState = field.StateLabels is { Length: 3 } };
          if (field.StateLabels is { Length: 3 } captions) ReserveRulerCaptionWidth(control, captions);
          void Save()
          {
            if (_syncingRulers || _setTableDisplay == null) return;
            bool? before = _tableDisplayValues.GetValueOrDefault(field.Key);
            bool? value = control.ThreeState ? before == false ? null : before == null : control.Checked;
            try { _setTableDisplay(field.Key, value); }
            catch (Exception ex) { Log.Write("NestTables", $"Cannot save table display setting {field.Key}: {ex.Message}"); }
            UpdateTableRulers();
          }
          if (control.ThreeState && control.ControlObject is System.Windows.Controls.CheckBox native)
            native.Click += (_, _) => Save();
          else control.CheckedChanged += (_, _) => Save();
          _tableDisplayControls.Add(field.Key, control);
        }
        _tableDisplaySchema = schema;
      }
      foreach (var field in fields)
      {
        var control = _tableDisplayControls[field.Key];
        _tableDisplayValues[field.Key] = field.Value;
        control.Checked = field.Value;
        control.Enabled = field.Enabled;
        control.Text = field.StateLabels is { Length: 3 } states ? states[field.Value == false ? 0 : field.Value == null ? 1 : 2] : field.Label;
      }
      ShowRulerChecks(fields.OrderBy(field => field.Row).Select(field => _tableDisplayControls[field.Key]).ToArray());
    }
    finally { _syncingRulers = syncing; }
  }

  private void BindCursorOrthoLines(VToolsApi tools)
  {
    if (tools.CursorLines is not { } get || tools.SetCursorLines is not { } set ||
      tools.CursorChanged is not { } changed) return;
    try
    {
      changed.AddEventHandler(null, (Action<bool>)SyncCursorOrthoLines);
      _getCursorOrthoLines = get;
      _setCursorOrthoLines = set;
      _cursorOrthoLinesChanged = changed;
      _cursorOrthoLines.Visible = true;
    }
    catch (Exception ex) { Log.Write("NestTables", $"Cursor ortho lines unavailable: {ex.Message}"); }
  }

  private void SyncCursorOrthoLines(bool enabled)
  {
    bool wasSyncing = _syncingRulers;
    _syncingRulers = true;
    try { _cursorOrthoLines.Checked = enabled; }
    finally { _syncingRulers = wasSyncing; }
  }

  private void UpdateTableRulers()
  {
    bool available = _started && HasTables && EnsureTableRulerOptions();
    _rulerOptions.Visible = available;
    if (available)
    {
      try
      {
        if (_getTableDisplay != null)
        {
          RenderTableDisplayCatalog();
          return;
        }
        var options = _getRulerOptions!();
        if (options.Length != 7) throw new InvalidOperationException("Unexpected vNest ruler options.");
        _syncingRulers = true;
        try
        {
          _rulerTicks.Checked = options[0]; _rulerSizes.Checked = options[1];
          _rulerInches.Checked = options[2]; _rulerFeet.Checked = options[3]; _rulerYards.Checked = options[4];
          _rulerGrid.Checked = options[5]; _rulerCursor.Checked = options[6];
          if (_getCursorOrthoLines != null) SyncCursorOrthoLines(_getCursorOrthoLines());
        }
        finally { _syncingRulers = false; }
        ShowRulerChecks(_legacyRulerChecks.Where(check => check.Visible).ToArray());
      }
      catch (Exception ex)
      {
        _rulerOptions.Visible = false;
        Log.Write("NestTables", $"vNest table rulers could not update: {ex.Message}");
      }
    }
    _rulerInches.Enabled = _rulerFeet.Enabled = _rulerYards.Enabled = _rulerSizes.Checked == true || _rulerCursor.Checked == true;
  }

  private void SaveTableRulerOptions()
  {
    try
    {
      if (!EnsureTableRulerOptions()) return;
      _setRulerOptions!(_rulerTicks.Checked == true, _rulerSizes.Checked == true, _rulerInches.Checked == true,
        _rulerFeet.Checked == true, _rulerYards.Checked == true, _rulerGrid.Checked, _rulerCursor.Checked == true, false);
      UpdateTableRulers();
    }
    catch (Exception ex) { Log.Write("NestTables", $"Cannot save vNest ruler settings: {ex.Message}"); }
  }

  private void DisposeTableRulers()
  {
    _rulerOptions.Visible = false;
  }

  internal Control ResizeTarget => _tree;
  internal bool HasTables { get; private set; }
  internal event EventHandler? TablesChanged;

  internal static TreeGridItem BuildTree(IReadOnlyList<TableMetric> tables, Func<double, CultureInfo, string?>? format = null)
  {
    var materials = new List<ITreeGridItem>();
    foreach (var material in tables.GroupBy(table => table.Material, StringComparer.OrdinalIgnoreCase)
      .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase))
    {
      long? parts = material.All(table => table.Parts.HasValue) ? material.Sum(table => table.Parts!.Value) : null;
      double? yards = material.All(table => table.Yards.HasValue) ? material.Sum(table => table.Yards!.Value) : null;
      var children = material.OrderBy(table => table.Name, StringComparer.CurrentCultureIgnoreCase)
        .Select(table => new DisplayRow(table.Name, table.Parts?.ToString(CultureInfo.CurrentCulture) ?? "n/a",
          YardText(table.Yards, format), false, table.Id){IsPatternSmith=table.IsPatternSmith})
        .Select(row => (ITreeGridItem)new TreeGridItem(new object[] { row.Table, row.Parts, row.Yards }) { Tag = row });
      var total = new DisplayRow(material.Key, parts?.ToString(CultureInfo.CurrentCulture) ?? "n/a", YardText(yards, format), true)
        {IsPatternSmith=material.Any(table=>table.IsPatternSmith)};
      materials.Add(new TreeGridItem(children, new object[] { total.Table, total.Parts, total.Yards })
        { Tag = total, Expanded = true });
    }
    return new TreeGridItem(materials, Array.Empty<object>());
  }

  internal static IEnumerable<Guid> SelectedTableIds(IEnumerable<TreeGridItem> items) =>
    items.SelectMany(item => item.Tag is DisplayRow { Summary: true }
      ? item.Children.OfType<TreeGridItem>() : new[] { item })
      .Select(item => item.Tag).OfType<DisplayRow>().Where(row => !row.Summary)
      .Select(row => row.Id).Distinct();

  internal static IEnumerable<TreeGridItem> VisibleItems(TreeGridItem root) =>
    root.Children.OfType<TreeGridItem>().SelectMany(item => item.Expanded
      ? new[] { item }.Concat(item.Children.OfType<TreeGridItem>()) : new[] { item });

  private void SetMaterialExpanded(ITreeGridItem item, bool expanded)
  {
    if (_updating || item is not TreeGridItem { Tag: DisplayRow { Summary: true } row }) return;
    if (expanded) _collapsedMaterials.Remove(row.Table);
    else _collapsedMaterials.Add(row.Table);
  }

  private static string YardText(double? yards, Func<double, CultureInfo, string?>? format)
  {
    const int tenthsPerYard = 10;
    if (yards is not double value || value < 0) return "n/a";
    if (format != null) return format(value, CultureInfo.CurrentCulture) ?? "n/a";
    double tenths = value * tenthsPerYard;
    if (!double.IsFinite(tenths)) return "n/a";

    // Match vNest: unit conversion can leave exact tenths just above their boundary.
    double boundary = Math.Floor(tenths);
    if (boundary > 0 && tenths <= Math.BitIncrement(Math.BitIncrement(boundary)))
      tenths = boundary;
    return (Math.Ceiling(tenths) / tenthsPerYard).ToString("0.0", CultureInfo.CurrentCulture);
  }

  internal void Update(RhinoDoc? doc, SelectionSnapshot snapshot)
  {
    var selection = snapshot.Objects;
    bool documentChanged = _doc?.RuntimeSerialNumber != doc?.RuntimeSerialNumber;
    if (documentChanged)
    {
      ClearTableHighlight();
      DisposeTableRulers();
      _collapsedMaterials.Clear();
      _dirty = true;
    }
    _doc = doc;
    var signature = snapshot.Key;
    if (!_dirty && signature.Matches(_signature)) return;
    if (_tree.IsEditing) _tree.CancelEdit();
    _signature = signature; _dirty = false; _trackedGroups.Clear();
    _editError.Visible = false;
    var selectedRows = documentChanged ? Array.Empty<DisplayRow>()
      : _tree.SelectedItems.OfType<TreeGridItem>().Select(item => item.Tag).OfType<DisplayRow>().ToArray();
    var selectedIds = selectedRows.Where(row => !row.Summary).Select(row => row.Id).ToHashSet();
    var selectedMaterials = selectedRows.Where(row => row.Summary).Select(row => row.Table)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    UpdateEditAvailability();
    _updating = true;
    try
    {
      _tableBorders.Clear();
      var tables = doc == null ? new List<TableMetric>() : ReadTables(doc, selection);
      _treeRoot = BuildTree(tables, _formatTableYards);
      foreach (var material in _treeRoot.Children.OfType<TreeGridItem>())
        if (material.Tag is DisplayRow row) material.Expanded = !_collapsedMaterials.Contains(row.Table);
      _tree.DataStore = _treeRoot;
      _tree.SelectedRows = VisibleItems(_treeRoot).Select((item, index) => (item, index))
        .Where(entry => entry.item.Tag is DisplayRow row
          && (row.Summary ? selectedMaterials.Contains(row.Table) : selectedIds.Contains(row.Id)))
        .Select(entry => entry.index).ToArray();
      HasTables = tables.Count > 0;
    }
    finally { _updating = false; }
    UpdateEditAvailability();
    TablesChanged?.Invoke(this, EventArgs.Empty);
    UpdateTableHighlight();
    UpdateTableRulers();
  }

  internal void SetActive(bool active)
  {
    _active = active;
    UpdateTableHighlight();
  }

  private void UpdateTableHighlight()
  {
    if (_updating) return;
    bool redraw = _tableHighlight.Enabled;
    var borders = new List<RhinoObject>();
    if (_started && _active && _doc != null)
      foreach (var id in SelectedTableIds(_tree.SelectedItems.OfType<TreeGridItem>()))
        if (_tableBorders.TryGetValue(id, out var border)) borders.Add(border);
    _tableHighlight.SetObjects(_doc, borders);
    _tableHighlight.Enabled = borders.Count > 0;
    if (redraw || _tableHighlight.Enabled) _doc?.Views.Redraw();
  }

  private void ClearTableHighlight()
  {
    bool redraw = _tableHighlight.Enabled;
    _tableHighlight.Enabled = false;
    _tableHighlight.SetObjects(null, Array.Empty<RhinoObject>());
    if (redraw) _doc?.Views.Redraw();
  }

  private List<TableMetric> ReadTables(RhinoDoc doc, IReadOnlyList<RhinoObject> selection)
  {
    var roots = new Dictionary<Guid, (RhinoObject Border, int Group, RhinoObject[] Members)>();
    var memberCache = new Dictionary<int, RhinoObject[]>();
    RhinoObject[] Members(int index)
    {
      if (!memberCache.TryGetValue(index, out var members))
        memberCache[index] = members = doc.Groups.GroupMembers(index) ?? Array.Empty<RhinoObject>();
      return members;
    }
    foreach (var obj in selection)
    {
      string? role = obj.Attributes.GetUserString("vNest.role");
      bool border = role == "table-border" || obj.Attributes.Name == "NestTable";
      if (!border && role is not ("table-label" or "table-label-frame")) continue;
      int[] groups = obj.Attributes.GetGroupList() ?? Array.Empty<int>();
      bool found = false;
      foreach (int index in groups)
      {
        if (index < 0 || index >= doc.Groups.Count || doc.Groups[index].IsDeleted) continue;
        var members = Members(index);
        var outline = members.FirstOrDefault(member => member.Geometry is Curve
          && (member.Attributes.GetUserString("vNest.role") == "table-border" || member.Attributes.Name == "NestTable"));
        if (outline == null) continue;
        if (role == null && !(doc.Groups[index].Name?.StartsWith("vNest_", StringComparison.Ordinal) == true
          && doc.Groups[index].Name.Contains("_table_", StringComparison.Ordinal))) continue;
        roots.TryAdd(doc.Groups[index].Id, (outline, index, members));
        _trackedGroups.Add(index); found = true;
      }
      if (!found && role == "table-border" && obj.Geometry is Curve)
        roots.TryAdd(obj.Id, (obj, -1, new[] { obj }));
    }
    var tables = new List<TableMetric>();
    foreach (var root in roots)
    {
      _tableBorders[root.Key] = root.Value.Border;
      try { tables.Add(ReadTable(doc, root.Key, root.Value.Border, root.Value.Group, root.Value.Members) with {IsPatternSmith=HasPatternSmithMaterial(root.Value.Border.Attributes)}); }
      catch (Exception ex)
      {
        Log.Write("NestTables", $"Table measurement failed: {ex.Message}");
        tables.Add(new TableMetric(root.Key, root.Value.Border.Attributes.GetUserString("vNest.tableName") ?? "Table",
          root.Value.Border.Attributes.GetUserString("vNest.material") ?? "Default", null, null));
      }
    }
    return tables;
  }

  private static bool HasPatternSmithMaterial(ObjectAttributes attributes)
  {
    string? json=attributes.GetUserString("vNest.tableSettings");
    if(string.IsNullOrWhiteSpace(json)||json.Length>MaximumTableSettingsCharacters)return false;
    try
    {
      using var document=System.Text.Json.JsonDocument.Parse(json);
      if(document.RootElement.ValueKind!=System.Text.Json.JsonValueKind.Object||!document.RootElement.TryGetProperty("Material",out var material)||
        material.ValueKind!=System.Text.Json.JsonValueKind.Object||!material.TryGetProperty("PatternSmith",out var reference)||reference.ValueKind!=System.Text.Json.JsonValueKind.Object)return false;
      return new[]{"Id","Name","Catalog"}.All(key=>reference.TryGetProperty(key,out var value)&&value.ValueKind==System.Text.Json.JsonValueKind.String&&!string.IsNullOrWhiteSpace(value.GetString()));
    }
    catch(System.Text.Json.JsonException){return false;}
  }

  private static TableMetric ReadTable(RhinoDoc doc, Guid id, RhinoObject border, int group, RhinoObject[] members)
  {
    var attributes = border.Attributes;
    string name = attributes.GetUserString("vNest.tableName") ?? (group >= 0 ? doc.Groups[group].Name : "Table");
    string material = attributes.GetUserString("vNest.material") ?? "Default";
    if (string.IsNullOrWhiteSpace(material)) material = "Default";
    var parts = PartInstances(doc, members);
    if (parts.Count == 0)
    {
      string? session = attributes.GetUserString("vNest.session");
      string? table = attributes.GetUserString("vNest.table");
      if (Guid.TryParse(session, out _) && !string.IsNullOrEmpty(table))
        parts = PartInstances(doc, (doc.Objects.FindByUserString("vNest.session", session, true,
          false, true, ObjectType.AnyObject) ?? Array.Empty<RhinoObject>())
            .Where(obj => obj.Attributes.GetUserString("vNest.table") == table));
    }
    long? count = parts.Count;
    bool storedCount = long.TryParse(attributes.GetUserString("vNest.partCount"), NumberStyles.Integer,
      CultureInfo.InvariantCulture, out long originalCount) && originalCount >= 0;
    if (parts.Count == 0 && storedCount) count = originalCount;
    Plane? labels = members.Where(obj => obj.Attributes.GetUserString("vNest.role") == "table-label")
      .Select(obj => obj.Geometry).OfType<TextEntity>().Select(text => (Plane?)text.Plane).FirstOrDefault();
    if (!labels.HasValue)
      labels = members.Where(obj => string.IsNullOrEmpty(obj.Attributes.GetUserString("vNest.part")))
        .Select(obj => obj.Geometry).OfType<TextEntity>().Select(text => (Plane?)text.Plane).FirstOrDefault();
    if (border.Geometry is not Curve curve || !TryBody(curve, labels, doc.ModelAbsoluteTolerance,
      out var frame, out double length, out double originX))
    {
      Log.Write("NestTables", $"Cannot resolve stock outline: table={name}, border={border.Id}, parts={count}, labelPlane={labels.HasValue}");
      return new TableMetric(id, name, material, null, count);
    }

    double? occupied = null;
    if (TryLength(attributes, "vNest.occupiedLength", out double used)
      && TryLength(attributes, "vNest.tableLength", out double originalLength) && originalLength > 0
      && (!count.HasValue || count.Value == originalCount))
      occupied = used * length / originalLength;

    if (!occupied.HasValue || !count.HasValue)
    {
      count ??= parts.Count;
      occupied ??= OccupiedLength(doc, parts.Values, frame, originX);
    }
    double? yards = doc.ModelUnitSystem is UnitSystem.None or UnitSystem.CustomUnits ? null
      : occupied * RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Yards);
    return new TableMetric(id, name, material, yards, count);
  }

  private static bool TryLength(ObjectAttributes attributes, string key, out double length) =>
    double.TryParse(attributes.GetUserString(key), NumberStyles.Float, CultureInfo.InvariantCulture, out length)
      && double.IsFinite(length) && length >= 0;

  private static Dictionary<string, List<RhinoObject>> PartInstances(RhinoDoc doc, IEnumerable<RhinoObject> objects)
  {
    var result = new Dictionary<string, List<RhinoObject>>(StringComparer.Ordinal);
    foreach (var obj in objects)
    {
      if (obj.IsDeleted || obj.Geometry is not Curve || !string.IsNullOrEmpty(obj.Attributes.GetUserString("vNest.role"))
        || IsGrain(doc, obj)) continue;
      string? instance = obj.Attributes.GetUserString("vNest.instance");
      if (string.IsNullOrEmpty(instance))
      {
        string? part = obj.Attributes.GetUserString("vNest.part");
        if (string.IsNullOrEmpty(part)) continue;
        instance = part + ":" + obj.Attributes.GetUserString("vNest.copy");
      }
      if (!result.TryGetValue(instance, out var items)) result[instance] = items = new List<RhinoObject>();
      items.Add(obj);
    }
    return result;
  }

  private static bool IsGrain(RhinoDoc doc, RhinoObject obj) =>
    string.Equals(obj.Attributes.Name, "GRAIN", StringComparison.OrdinalIgnoreCase)
    || string.Equals(LeafLayer(doc, obj), "GRAIN", StringComparison.OrdinalIgnoreCase);

  private static string LeafLayer(RhinoDoc doc, RhinoObject obj) => obj.Attributes.LayerIndex >= 0
    && obj.Attributes.LayerIndex < doc.Layers.Count ? doc.Layers[obj.Attributes.LayerIndex].FullPath.Split("::").Last() : "";

  private static double? OccupiedLength(RhinoDoc doc, IEnumerable<List<RhinoObject>> parts, Plane frame, double originX)
  {
    double maximum = originX;
    foreach (var items in parts)
    {
      var closed = items.Where(obj => obj.Geometry is Curve { IsClosed: true } curve
        && curve.TryGetPlane(out _, doc.ModelAbsoluteTolerance)).ToArray();
      var cutting = closed.Where(obj => !LeafLayer(doc, obj).Equals("Reference", StringComparison.OrdinalIgnoreCase)).ToArray();
      if (cutting.Length > 0) closed = cutting;
      if (closed.Length > 0)
      {
        foreach (var obj in closed) maximum = Math.Max(maximum, obj.Geometry.GetBoundingBox(frame).Max.X);
        continue;
      }
      var curves = items.Select(obj => (Curve)obj.Geometry)
        .Where(curve => curve.IsInPlane(frame, doc.ModelAbsoluteTolerance)).ToArray();
      using var regions = Curve.CreateBooleanRegions(curves, frame, true, doc.ModelAbsoluteTolerance);
      if (regions == null || regions.RegionCount == 0) return null;
      for (int i = 0; i < regions.RegionCount; i++)
        foreach (var outline in regions.RegionCurves(i))
        {
          using (outline) maximum = Math.Max(maximum, outline.GetBoundingBox(frame).Max.X);
        }
    }
    return Math.Max(0, maximum - originX);
  }

  internal static bool TryBody(Curve curve, Plane? labelPlane, double tolerance,
    out Plane frame, out double length, out double originX)
  {
    frame = Plane.Unset; length = 0; originX = 0;
    if (!curve.TryGetPolyline(out var polyline) || !polyline.IsClosed || polyline.Count < 5
      || !curve.TryGetPlane(out var plane, tolerance)) return false;
    if (labelPlane.HasValue && TryBodyInFrame(polyline, labelPlane.Value, tolerance,
      out length, out originX))
    {
      frame = labelPlane.Value;
      return true;
    }
    int count = polyline.Count - 1;
    double bestWidth = 0, bestDistance = double.MaxValue;
    for (int i = 0; i < count; i++)
    {
      var a = polyline[(i - 1 + count) % count]; var b = polyline[i];
      var c = polyline[(i + 1) % count]; var d = polyline[(i + 2) % count];
      var previous = b - a; var middle = c - b; var next = d - c;
      double first = previous.Length, width = middle.Length, last = next.Length;
      if (first <= tolerance || width <= tolerance || Math.Abs(first - last) > Math.Max(tolerance * 2, first * 1e-8)) continue;
      previous.Unitize(); middle.Unitize(); next.Unitize();
      if (previous * next > -0.999999 || Math.Abs(previous * middle) > 1e-6) continue;
      if (labelPlane.HasValue && Math.Abs(middle * labelPlane.Value.YAxis) < 0.999999) continue;
      double distance = a.DistanceTo(polyline[0]) + d.DistanceTo(polyline[0]);
      if (width < bestWidth - tolerance || Math.Abs(width - bestWidth) <= tolerance && distance >= bestDistance) continue;
      bestWidth = width; bestDistance = distance;
      frame = labelPlane ?? new Plane(a, previous, Vector3d.CrossProduct(plane.Normal, previous));
      length = (first + last) / 2;
      originX = Math.Min((a - frame.Origin) * frame.XAxis, (d - frame.Origin) * frame.XAxis);
    }
    return length > tolerance;
  }

  private static bool TryBodyInFrame(Polyline polyline, Plane frame, double tolerance,
    out double length, out double originX)
  {
    length = 0; originX = 0;
    double widest = 0;
    var points = polyline.Select(point =>
    {
      var delta = point - frame.Origin;
      return (X: delta * frame.XAxis, Y: delta * frame.YAxis);
    }).ToArray();
    for (int i = 0; i < points.Length - 1; i++)
    {
      var a = points[i]; var b = points[i + 1];
      double width = Math.Abs(a.Y - b.Y);
      if (Math.Abs(a.X - b.X) > tolerance || width <= widest + tolerance) continue;
      double bottom = Math.Min(a.Y, b.Y);
      var edge = points.Where(point => Math.Abs(point.Y - bottom) <= tolerance).ToArray();
      if (edge.Length < 2) continue;
      double minimum = edge.Min(point => point.X), maximum = edge.Max(point => point.X);
      if (maximum - minimum <= tolerance) continue;
      widest = width; originX = minimum; length = maximum - minimum;
    }
    return length > tolerance;
  }

  internal void Start()
  {
    if (_started) return;
    _started = true;
    RhinoDoc.CloseDocument += OnDocumentClosed;
    _dirty = true;
    UpdateEditAvailability();
    UpdateTableHighlight();
    UpdateTableRulers();
  }
  internal void Stop()
  {
    ClearTableHighlight();
    DisposeTableRulers();
    if (!_started) return;
    _started = false;
    if (_tree.IsEditing) _tree.CancelEdit();
    _yardageDisplayChanged?.RemoveEventHandler(null, (Action)OnYardageDisplayChanged);
    _yardageDisplayChanged = null;
    _formatTableYards = null;
    _editPlacedTables = null;
    _renamePlacedTable = null;
    _editTablePlotOptions = null;
    _boundTableEditor = null;
    _tableDisplayChanged?.RemoveEventHandler(null, (Action)OnTableDisplayChanged);
    _tableDisplayChanged = null;
    _getTableDisplay = null;
    _setTableDisplay = null;
    _cursorOrthoLinesChanged?.RemoveEventHandler(null, (Action<bool>)SyncCursorOrthoLines);
    _cursorOrthoLinesChanged = null;
    _getCursorOrthoLines = null;
    _setCursorOrthoLines = null;
    _cursorOrthoLines.Visible = false;
    _getRulerOptions = null;
    _setRulerOptions = null;
    _editAllButton.Enabled = false;
    RhinoDoc.CloseDocument -= OnDocumentClosed;
  }
  internal void InvalidateTargets() => _dirty = true;

  internal bool InvalidateObject(RhinoObject? obj)
  {
    if (!HasTables) return false;
    if (obj != null && !_tableBorders.Values.Any(border => border.Id == obj.Id)
      && !(obj.Attributes.GetGroupList() ?? []).Any(_trackedGroups.Contains)) return false;
    _dirty = true;
    return true;
  }

  internal void CommandEnded()
  {
    UpdateEditAvailability();
    if (HasTables && !_dirty) UpdateTableRulers();
  }

  private void OnDocumentClosed(object? sender, DocumentEventArgs e)
  { if (_doc?.RuntimeSerialNumber == e.DocumentSerialNumber) Update(null, SelectionSnapshot.Empty); }

  private void QueueRefresh()
  {
    if (_started && _doc != null) RefreshRequested?.Invoke(_doc);
  }

  private sealed class TableHighlightConduit : DisplayConduit
  {
    private uint _documentSerial;
    private IReadOnlyList<RhinoObject> _borders = Array.Empty<RhinoObject>();

    internal void SetObjects(RhinoDoc? doc, IReadOnlyList<RhinoObject> borders)
    {
      _documentSerial = doc?.RuntimeSerialNumber ?? 0;
      _borders = borders;
    }

    protected override void DrawOverlay(DrawEventArgs e)
    {
      base.DrawOverlay(e);
      if (_documentSerial == 0 || _documentSerial != e.RhinoDoc?.RuntimeSerialNumber) return;
      foreach (var border in _borders)
        if (!border.IsDeleted && !border.IsHidden && border.Geometry is Curve curve)
          e.Display.DrawCurve(curve, InspectionHighlightPalette.Outline, 3);
    }
  }
}
