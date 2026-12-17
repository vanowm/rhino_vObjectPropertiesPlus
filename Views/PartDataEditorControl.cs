using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.DocObjects;
using vObjectPropertiesPlus.Helpers;
using Environment = System.Environment;
using PartMaterialChoice = vObjectPropertiesPlus.Helpers.MaterialAppearance.PartMaterialChoice;

namespace vObjectPropertiesPlus.Views;

internal sealed class PartDataEditorControl : Panel
{
  private const int LabelWidth = 80;
  private const int FieldWidth = 90;
  private const int RowHeight = 20;
  private const int MaterialControlGap = 2;
  private const string PlacedFieldTip = "Current placement of a nested copy. Edit the placement in vNest.";
  private const string PlacementUnavailable = "Unavailable"; // No table frame or saved pose metadata was found.
  private const string PlacedNumberFormat = "0.######"; // Table-local coordinates and source-relative angles, up to six decimal places.
  private readonly DropDown _parts = new() { Height = RowHeight, Width = FieldWidth };
  private readonly Label _error = new() { Wrap = WrapMode.Word, TextColor = Color.FromArgb(175, 40, 35), Visible = false };
  private readonly GridView _grid = new() { AllowMultipleSelection = true, ShowHeader = true };
  private readonly TextBox _search = new() { PlaceholderText = "Search", Height = RowHeight };
  private readonly TabControl _tabs;
  private readonly Panel _nestHost;
  private readonly Panel _customHost;
  private readonly Panel _fieldHost = new();
  private readonly PartFieldCatalog _partFields = new();
  private readonly Func<string, Image?> _icon;
  private string[] _fieldSignature = Array.Empty<string>();
  private (string Key, string Label)[] _partChoices = Array.Empty<(string, string)>();
  private readonly List<Action<IReadOnlyList<(PartDataTarget Target, JsonObject Record)>>> _fieldRefreshers = new();
  private readonly List<Action> _fieldAvailability = new();
  private readonly Button _add;
  private readonly Button _delete;
  private readonly Button _reset;
  private readonly Bitmap _resetIcon = PictureEditorControl.CreateResetIcon(true);
  private readonly Bitmap _disabledResetIcon = PictureEditorControl.CreateResetIcon(false);
  private readonly TextBox _name = new() { Height = RowHeight, Width = FieldWidth,
    ToolTip = "Part display name only; empty restores the derived name. Drawing labels and group names are unchanged." };
  private bool _nameDirty;
  private SelectionSnapshot _snapshot = SelectionSnapshot.Empty;
  private IReadOnlyList<RhinoObject> _selection => _snapshot.Objects;
  private IReadOnlyList<PartDataTarget> _targets = Array.Empty<PartDataTarget>();
  private RhinoDoc? _doc;
  private string? _focusedPartKey;
  private SelectionKey? _targetSignature;
  private readonly PartMembershipIndex _membership = new();
  private Dictionary<string, PartDataStore.PartRecord>? _records;
  private bool _targetsDirty = true;
  private bool _started;
  private bool _updating;
  internal event Action<RhinoDoc>? RefreshRequested;
  private bool _nestValid;
  private bool _hasPlacedSelection;
  private bool _customValid;
  private string _editingKey = "";
  private string _editingValue = "";
  private string[] _editingTargets = Array.Empty<string>();
  private uint _editingDocSerial;
  private sealed class MaterialEditor(ComboBox input, Button manager)
  {
    internal ComboBox Input { get; } = input;
    internal Button Manager { get; } = manager;
    internal MaterialAppearance.SelectedMaterialSwatch SelectedSwatch { get; } = new();
    internal Dictionary<string, JsonObject> Presets { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal PartMaterialChoice[] Choices { get; set; } = [];
    internal IReadOnlyDictionary<string, int> Swatches { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    internal bool SwatchesRequested { get; set; }
    internal int SwatchRequestId { get; set; }
    internal bool PopupOpen => Input.ControlObject is System.Windows.Controls.ComboBox { IsDropDownOpen: true };
    internal System.Windows.Controls.ComboBox? Native { get; set; }
  }

  private sealed class FieldRow(string key, string value)
  {
    public string Key { get; set; } = key;
    public string Value { get; set; } = value;
  }

  internal PartDataEditorControl(int height, Func<string, Image?> icon)
  {
    _icon = icon;
    _tabs = new TabControl { Height = height };
    _parts.Width = FieldWidth - 25;
    _add = ToolButton(icon("New"), "Add custom field", AddField);
    _delete = ToolButton(icon("Delete"), "Delete selected custom fields", DeleteFields);
    _reset = ToolButton(_resetIcon, "Reset nesting settings; keep part name and custom fields", ResetNesting);
    _name.TextChanged += (_, _) => { if (!_updating) _nameDirty = true; };
    _name.LostFocus += (_, _) => Run(CommitName);
    _name.KeyDown += (_, e) => { if (e.Key == Keys.Enter) { Run(CommitName); e.Handled = true; } };
    _parts.SelectedIndexChanged += (_, _) =>
    {
      if (_updating || Loading) return;
      _focusedPartKey = _parts.SelectedKey;
      if (string.IsNullOrEmpty(_focusedPartKey)) _focusedPartKey = null;
      RefreshRecords();
      TargetsChanged?.Invoke(this, EventArgs.Empty);
    };

    _nestHost = new Panel { Content = new Scrollable { Border = BorderType.None, Content = _fieldHost, ExpandContentWidth = true } };

    _grid.Columns.Add(new GridColumn { HeaderText = "Key", Width = 95, Editable = true,
      DataCell = new TextBoxCell { Binding = Binding.Property<FieldRow, string>(row => row.Key) } });
    _grid.Columns.Add(new GridColumn { HeaderText = "Value", Width = 95, Expand = true, Editable = true,
      DataCell = new TextBoxCell { Binding = Binding.Property<FieldRow, string>(row => row.Value) } });
    _grid.CellEditing += (_, e) =>
    {
      if (e.Item is not FieldRow row) return;
      _editingKey = row.Key; _editingValue = row.Value;
      _editingTargets = TargetKeys(); _editingDocSerial = _doc?.RuntimeSerialNumber ?? 0;
    };
    _grid.CellEdited += (_, e) => Run(() => CommitCell(e));
    _grid.SelectionChanged += (_, _) => _delete.Enabled = _customValid && _grid.SelectedItems.Any();
    _search.TextChanged += (_, _) => { if (!_updating) RefreshCustomRows(); };
    var copy = new ButtonMenuItem { Text = "Copy key and value" };
    copy.Click += (_, _) => Clipboard.Instance.Text = string.Join(Environment.NewLine,
      _grid.SelectedItems.OfType<FieldRow>().Select(row => row.Key + "\t" + row.Value));
    var newItem = new ButtonMenuItem { Text = "New" }; newItem.Click += (_, _) => Run(AddField);
    var deleteItem = new ButtonMenuItem { Text = "Delete" }; deleteItem.Click += (_, _) => Run(DeleteFields);
    _grid.ContextMenu = new ContextMenu { Items = { newItem, deleteItem, new SeparatorMenuItem(), copy } };
    var toolbar = new StackLayout { Orientation = Orientation.Horizontal, Spacing = 2,
      Items = { _add, _delete, new StackLayoutItem(_search, true) } };
    var fields = new TableLayout { Padding = new Padding(5), Spacing = new Size(2, 4),
      Rows = { new TableRow(toolbar), new TableRow(_grid) { ScaleHeight = true } } };
    _customHost = new Panel { Content = fields };
    _tabs.Pages.Add(new TabPage { Text = "Nesting", Content = _nestHost });
    _tabs.Pages.Add(new TabPage { Text = "Custom Fields", Content = _customHost });
    Content = new StackLayout { Spacing = 3, HorizontalContentAlignment = HorizontalAlignment.Stretch,
      Padding = new Padding(10, 2, 6, 2), Items =
      {
        new TableLayout { Spacing = new Size(4, 1), Rows =
        { Row("Part", new StackLayout { Orientation = Orientation.Horizontal, Spacing = 2,
          Items = { new StackLayoutItem(_parts, true), _reset } }), Row("Name", _name) } },
        _tabs, _error
      } };
  }

  internal Control ResizeTarget => _tabs;
  internal bool HasParts { get; private set; }
  internal SectionWork Discovery { get; } = new("Part Data");
  private bool Loading => Discovery.Pending;
  internal event EventHandler? TargetsChanged;
  internal RhinoObject? FocusedPartBoundary => _started && !Loading && _doc != null
    && _focusedPartKey != null
    && _targets.FirstOrDefault(target => target.Key == _focusedPartKey) is { } target
      ? _doc.Objects.FindId(target.BoundaryId) : null;

  private Button ToolButton(Image? image, string tooltip, Action action)
  {
    var button = new Button { Image = image, Width = 23, Height = RowHeight, ToolTip = tooltip };
    if (image == null)
      button.Text = tooltip.StartsWith("Add", StringComparison.Ordinal) ? "+"
        : tooltip.StartsWith("Delete", StringComparison.Ordinal) ? "x" : "...";
    button.Click += (_, _) => Run(action);
    return button;
  }

  private static TableRow Row(string label, Control control) => new(
    new TableCell(new Label { Text = label, Width = LabelWidth, Wrap = WrapMode.Word }, false),
    new TableCell(control, true));

  private static string Common<T>(IReadOnlyList<T> records, Func<T, string> value)
  {
    if (records.Count == 0) return "";
    string first = value(records[0]);
    return records.All(data => value(data) == first) ? first : PartDataStore.MixedValue;
  }

  private bool? SourceMark(PartDataTarget target, PartFieldCatalog.Field field) =>
    field.SourceAttribute == null ? null : bool.TryParse(_doc?.Objects.FindId(target.BoundaryId)?.Attributes.GetUserString(field.SourceAttribute),
      out bool marked) && marked;

  private void RefreshFieldEditors(IReadOnlyList<PartFieldCatalog.Field> fields, IReadOnlyList<(PartDataTarget Target, JsonObject Record)> records)
  {
    var signature = fields.Select(field => field.Signature).ToArray();
    if (!_fieldSignature.SequenceEqual(signature))
    {
      _fieldSignature = signature;
      _fieldRefreshers.Clear();
      _fieldAvailability.Clear();
      var layout = new TableLayout { Spacing = new Size(4, 2), Padding = new Padding(2, 5) };
      foreach (var field in fields)
        layout.Rows.Add(Row(field.Label, CreateFieldEditor(field)));
      var previous = _fieldHost.Content;
      _fieldHost.Content = layout;
      previous?.Dispose();
    }
    foreach (var refresh in _fieldRefreshers) refresh(records);
  }

  private Control CreateFieldEditor(PartFieldCatalog.Field field)
  {
    if (field.Type == PartFieldCatalog.Kind.Material)
      return CreateMaterialEditor(field);
    if (field.Type == PartFieldCatalog.Kind.VectorGroup)
    {
      var edit = new Button { Text = "Edit...", Height = RowHeight, Width = FieldWidth, ToolTip = field.Tip };
      edit.Click += (_, _) => Run(() => EditVectorGroup(field));
      _fieldAvailability.Add(() => edit.Enabled = CurrentTargets().Count == 1);
      return edit;
    }
    bool placementField = field.Key is "Table" or "Angle" or "X" or "Y" or "Flipped";
    bool ReadOnlyPlacement() => placementField && _hasPlacedSelection;
    void Save(JsonNode? value)
    {
      if (!ReadOnlyPlacement()) Apply(false, (target, data) => field.Write(data, value, SourceMark(target, field)));
    }
    JsonNode? Read((PartDataTarget Target, JsonObject Record) part) => field.Read(part.Record, SourceMark(part.Target, field));
    string FieldValue((PartDataTarget Target, JsonObject Record) part) => Read(part)?.ToJsonString() ?? "null";
    if (field.Type == PartFieldCatalog.Kind.Boolean && !field.Nullable)
    {
      var check = new CheckBox { Height = RowHeight, ToolTip = field.Tip };
      check.CheckedChanged += (_, _) =>
      {
        if (!_updating && check.Checked is bool value) Save(JsonValue.Create(value));
      };
      _fieldRefreshers.Add(records =>
      {
        string common = Common(records, FieldValue);
        check.ThreeState = common == PartDataStore.MixedValue || ReadOnlyPlacement() && common == "null";
        check.Checked = check.ThreeState ? null : common == "true";
      });
      if (placementField) _fieldAvailability.Add(() =>
      {
        check.Enabled = !ReadOnlyPlacement();
        check.ToolTip = ReadOnlyPlacement() ? PlacedFieldTip : field.Tip;
      });
      return check;
    }
    if (field.Type is PartFieldCatalog.Kind.Boolean or PartFieldCatalog.Kind.Choice)
    {
      var values = new List<PartFieldCatalog.Choice>();
      if (field.Nullable) values.Add(new("Default", null));
      if (field.Type == PartFieldCatalog.Kind.Boolean)
      {
        values.Add(new("No", JsonValue.Create(false)));
        values.Add(new("Yes", JsonValue.Create(true)));
      }
      else values.AddRange(field.Choices);
      var drop = new DropDown { Width = FieldWidth, Height = RowHeight, ToolTip = field.Tip,
        DataStore = values.Select(item => item.Label).Append(PartDataStore.MixedValue).ToArray() };
      drop.SelectedIndexChanged += (_, _) =>
      {
        if (!_updating && drop.SelectedIndex >= 0 && drop.SelectedIndex < values.Count)
          Save(values[drop.SelectedIndex].Value);
      };
      _fieldRefreshers.Add(records =>
      {
        string common = Common(records, FieldValue);
        int index = values.FindIndex(item => (item.Value?.ToJsonString() ?? "null") == common);
        drop.SelectedIndex = index < 0 ? values.Count : index;
      });
      return drop;
    }
    var box = new TextBox { Width = FieldWidth, Height = RowHeight, PlaceholderText = field.Nullable ? "Default" : "", ToolTip = field.Tip };
    bool dirty = false;
    box.TextChanged += (_, _) => { if (!_updating) dirty = true; };
    void Commit()
    {
      if (_updating || !dirty || box.Text == PartDataStore.MixedValue) return;
      dirty = false;
      Save(PartFieldCatalog.Parse(field, box.Text));
    }
    box.LostFocus += (_, _) => Run(Commit);
    box.KeyDown += (_, e) => { if (e.Key == Keys.Enter) { Run(Commit); e.Handled = true; } };
    _fieldRefreshers.Add(records => { box.Text = Common(records, part => PartFieldCatalog.Display(field, Read(part))); dirty = false; });
    if (placementField) _fieldAvailability.Add(() =>
    {
      box.ReadOnly = ReadOnlyPlacement();
      box.ToolTip = ReadOnlyPlacement() ? PlacedFieldTip : field.Tip;
    });
    return box;
  }

  private Control CreateMaterialEditor(PartFieldCatalog.Field field)
  {
    var input = new ComboBox { Width = FieldWidth - 25 - MaterialAppearance.SwatchSize - MaterialControlGap,
      Height = RowHeight, ToolTip = field.Tip,
      ItemTextBinding = Binding.Property<PartMaterialChoice, string>(item => item.Name) };
    MaterialEditor? editor = null;
    void OpenManager()=>Run(()=>OpenMaterialManager(editor!,field));
    var manager = MaterialAppearance.TryCreateManagerButton(OpenManager)
      ?? ToolButton(_icon("EditNestTables"), "Open Material Manager", () => OpenMaterialManager(editor!, field));
    var state = editor = new MaterialEditor(input, manager);
    input.Load += (_, _) =>
    {
      if (input.ControlObject is not System.Windows.Controls.ComboBox native || ReferenceEquals(state.Native, native)) return;
      state.Native = native;
      try { MaterialAppearance.StylePartPicker(native); }
      catch (Exception ex) { Log.Write("PartData", $"Material picker styling unavailable: {ex.GetBaseException().Message}"); }
    };
    bool dirty = false, refreshAfterClose = false, commitQueued = false;
    uint? displayedDocument = null;
    string[] displayedKeys = [];
    // A mouse click can focus the combo before WPF marks its popup open.
    input.GotFocus += (_, _) => Application.Instance.AsyncInvoke(() =>
    {
      if (!input.IsDisposed && !dirty && !state.PopupOpen) Run(() => RefreshMaterialChoices(state, field));
    });
    input.TextChanged += (_, _) =>
    {
      if (!_updating) dirty = true;
      RefreshSelectedMaterialSwatch(state);
    };
    input.SelectedIndexChanged += (_, _) => { if (!_updating && input.SelectedIndex >= 0) dirty = true; };
    void Commit()
    {
      if (_updating || state.PopupOpen || !dirty || input.Text == PartDataStore.MixedValue) return;
      dirty = false;
      string name = PartDataStore.NormalizeMaterial(input.Text);
      state.Presets.TryGetValue(name, out var recipe);
      if (recipe?["Name"]?.GetValue<string>() is {} presetName) name = presetName;
      Apply(false, data =>
      {
        field.Write(data, name.Length == 0 ? null : JsonValue.Create(name));
        if (field.RecipeKey is {} recipeKey)
          data[recipeKey] = recipe == null ? null : PartDataStore.Clone(recipe);
      });
    }
    void QueueCommit()
    {
      if (commitQueued || input.IsDisposed) return;
      commitQueued = true;
      uint? document = displayedDocument;
      var keys = displayedKeys;
      Application.Instance.AsyncInvoke(() =>
      {
        commitQueued = false;
        if (input.IsDisposed || state.PopupOpen) return;
        if (refreshAfterClose || document != _doc?.RuntimeSerialNumber || !keys.SequenceEqual(TargetKeys()))
        {
          refreshAfterClose = dirty = false;
          _records = null;
          QueueRefresh();
        }
        else Run(Commit);
        Run(() => PublishMaterialSwatches(state));
      });
    }
    input.DropDownClosed += (_, _) => QueueCommit();
    input.LostFocus += (_, _) => { if (!state.PopupOpen) QueueCommit(); };
    input.KeyDown += (_, e) => { if (e.Key == Keys.Enter && !state.PopupOpen) { QueueCommit(); e.Handled = true; } };
    _fieldRefreshers.Add(records =>
    {
      if (state.PopupOpen) { refreshAfterClose = true; return; }
      LoadMaterials(state, field, records.Select(part => part.Record).ToList());
      input.Text = Common(records, part => field.Read(part.Record)?.GetValue<string>() ?? "");
      RefreshSelectedMaterialSwatch(state);
      displayedDocument = _doc?.RuntimeSerialNumber;
      displayedKeys = records.Select(part => part.Target.Key).ToArray();
      dirty = false;
    });
    _fieldAvailability.Add(() => state.Manager.Enabled = _nestValid && IsMaterialManagerAvailable());
    return new StackLayout { Orientation = Orientation.Horizontal, Spacing = MaterialControlGap,
      VerticalContentAlignment = VerticalAlignment.Center,
      Items = { state.SelectedSwatch, new StackLayoutItem(input, true), manager } };
  }

  internal void Start()
  {
    if (_started) return;
    _started = true;
    RhinoDoc.UserStringChanged += OnUserStringChanged;
    InvalidateTargets();
  }

  internal void Stop()
  {
    if (!_started) return;
    _started = false;
    RhinoDoc.UserStringChanged -= OnUserStringChanged;
    InvalidateTargets();
    TargetsChanged?.Invoke(this, EventArgs.Empty);
  }

  internal void InvalidateTargets(bool clearMembership = true)
  {
    Discovery.Cancel();
    _targetsDirty = true;
    _records = null;
    if (clearMembership) _membership.Clear();
  }

  internal void InvalidateGroup(int group)
  {
    if (group < 0) _membership.Clear();
    else _membership.Invalidate(group);
    InvalidateTargets(false);
  }

  internal void Update(RhinoDoc? doc, SelectionSnapshot snapshot)
  {
    IReadOnlyList<RhinoObject> selection = snapshot.Objects;
    Discovery.Cancel();
    bool newDocument = _doc?.RuntimeSerialNumber != doc?.RuntimeSerialNumber;
    bool newSingleObject = selection.Count == 1 && (_selection.Count != 1 || _selection[0].Id != selection[0].Id);
    _doc = doc;
    _snapshot = snapshot;
    if (newDocument) InvalidateTargets();
    if (newDocument || newSingleObject) _focusedPartKey = null;
    if (VToolsApi.Current is not { } tools || (tools.Parts == null && tools.PartSteps == null))
    {
      HasParts = false;
      TargetsChanged?.Invoke(this, EventArgs.Empty);
      return;
    }
    var signature = snapshot.Key;
    if (doc == null || selection.Count == 0)
    {
      _targets = Array.Empty<PartDataTarget>();
      _targetSignature = signature;
      _focusedPartKey = null;
    }
    else if (_targetsDirty || !signature.Matches(_targetSignature))
    {
      HasParts = selection.Any(obj => obj.ObjectType == ObjectType.Curve || PartDataTargets.IsCandidate(obj));
      if (HasParts)
      {
        Discovery.Request(DiscoverAsync);
        TargetsChanged?.Invoke(this, EventArgs.Empty);
        return;
      }
      _targets = [];
      _targetSignature = signature;
    }
    BindTargets();
  }

  private async Task DiscoverAsync(Func<Task> checkpoint)
  {
    if (_doc == null || !_started) return;
    var snapshot = _snapshot;
    var timer = Stopwatch.StartNew();
    try
    {
      _membership.Begin(_doc.RuntimeSerialNumber, _doc.ModelAbsoluteTolerance);
      bool cached = _membership.TryResolve(snapshot.Key, snapshot.OrderedIds, out var targets);
      if (!cached)
      {
        targets = await PartDataTargets.ResolveAsync(_doc, snapshot.Objects, _membership, checkpoint);
        _membership.RememberSelection(snapshot.Key, targets);
      }
      double lookupMs = timer.Elapsed.TotalMilliseconds;
      var records = new Dictionary<string, PartDataStore.PartRecord>(targets.Count, StringComparer.Ordinal);
      foreach (var target in targets)
      {
        await checkpoint();
        records.Add(target.Key, PartDataStore.ReadRecord(_doc, target));
      }
      await checkpoint();
      _targets = targets;
      _targetsDirty = false;
      _targetSignature = snapshot.Key;
      BindTargets(records);
      if (timer.ElapsedMilliseconds >= 20 || cached)
        Log.Write("PartData", $"objects={snapshot.Objects.Length}, parts={targets.Count}, cached={cached}, "
          + $"indexed-groups={_membership.GroupCount}, lookup={lookupMs:0.0}ms, records and controls={timer.Elapsed.TotalMilliseconds - lookupMs:0.0}ms");
    }
    catch (OperationCanceledException) { throw; }
    catch
    {
      _targetsDirty = true;
      _targets = [];
      HasParts = false;
      TargetsChanged?.Invoke(this, EventArgs.Empty);
      throw;
    }
  }

  private void BindTargets(Dictionary<string, PartDataStore.PartRecord>? prepared = null)
  {
    HasParts = _targets.Count > 0;
    _updating = true;
    try
    {
      if (_focusedPartKey != null && !_targets.Any(target => target.Key == _focusedPartKey))
        _focusedPartKey = null;
      _parts.Enabled = HasParts;
    }
    finally { _updating = false; }
    if (!HasParts) _records = null;
    else if (_partFields.RefreshSchema() || prepared != null || _records == null)
    {
      _records = prepared;
      RefreshRecords();
    }
    TargetsChanged?.Invoke(this, EventArgs.Empty);
  }

  private IReadOnlyList<PartDataTarget> CurrentTargets() => _focusedPartKey == null ? _targets
    : _targets.Where(target => target.Key == _focusedPartKey).ToArray();
  private string[] TargetKeys() => CurrentTargets().Select(target => target.Key).ToArray();

  private void RefreshRecords()
  {
    if (_doc == null || _targets.Count == 0) return;
    _records ??= _targets.ToDictionary(target => target.Key,
      target => PartDataStore.ReadRecord(_doc, target), StringComparer.Ordinal);
    var targets = CurrentTargets();
    var data = targets.Select(target => _records[target.Key]).ToArray();
    var nest = data.Select(record => record.Nest).OfType<JsonObject>().ToList();
    var custom = data.Select(record => record.Custom).OfType<JsonObject>().ToList();
    var errors = data.SelectMany(record => new[] { record.NestError, record.CustomError }).OfType<string>().ToArray();
    _nestValid = data.Length > 0 && data.Length == nest.Count;
    _customValid = data.Length > 0 && data.Length == custom.Count;
    _updating = true;
    try
    {
      _name.Text = data.Length == 1 ? data[0].Name : PartDataStore.MixedValue;
      _name.Enabled = data.Length > 0;
      _name.ReadOnly = data.Length != 1;
      _nameDirty = false;
      var fields = _partFields.Discover(nest);
      RefreshPartChoices(fields);
      var placements = PartDataTargets.ReadPlacements(_doc, targets, _membership);
      _hasPlacedSelection = placements.Count > 0;
      if (_nestValid)
        RefreshFieldEditors(fields, targets.Zip(nest, (target, record) =>
          (target, placements.TryGetValue(target.Key, out var placed) ? PlacedFields(record, placed) : record)).ToArray());
      _fieldHost.Enabled = _nestValid;
      foreach (var refresh in _fieldAvailability) refresh();
      _reset.Enabled = data.Any(record => record.HasNest);
      _reset.Image = _reset.Enabled ? _resetIcon : _disabledResetIcon;
      _add.Enabled = _customValid; _grid.Enabled = _customValid; _search.Enabled = _customValid;
      _error.Text = string.Join(Environment.NewLine, errors.Distinct());
      _error.Visible = errors.Length > 0;
      RefreshCustomRows(custom);
    }
    finally { _updating = false; }
  }

  private static JsonObject PlacedFields(JsonObject settings, PartDataTargets.PlacedPart placed)
  {
    string Number(double? value) => value?.ToString(PlacedNumberFormat, CultureInfo.CurrentCulture) ?? PlacementUnavailable;
    var display = PartDataStore.Clone(settings);
    display["Table"] = string.IsNullOrWhiteSpace(placed.Table) ? PlacementUnavailable : placed.Table;
    display["Angle"] = Number(placed.Angle);
    display["X"] = Number(placed.X);
    display["Y"] = Number(placed.Y);
    display["Flipped"] = placed.Flipped.HasValue ? JsonValue.Create(placed.Flipped.Value) : null;
    return display;
  }

  private void RefreshPartChoices(IReadOnlyList<PartFieldCatalog.Field> fields)
  {
    if (_doc == null || _records == null) return;
    var typeFields = fields.Where(field => field.PartType != null).ToArray();
    var choices = _targets.Select(target =>
    {
      var labels = new List<string>();
      string? explicitType = _doc.Objects.FindId(target.BoundaryId)?.Attributes.GetUserString(PartFieldCatalog.PartTypeAttribute);
      if (!string.IsNullOrWhiteSpace(explicitType)) labels.Add(explicitType);
      var data = _records[target.Key];
      if (data.Nest is { } record)
      {
        foreach (var field in typeFields)
          if (field.Read(record, SourceMark(target, field)) is JsonValue value && value.TryGetValue<bool>(out bool marked) && marked)
            labels.Add(field.PartType!);
      }
      string name = data.Name;
      string label = labels.Count == 0 ? name : name + " (" + string.Join(", ", labels.Distinct()) + ")";
      return (target.Key, Label: label);
    }).ToList();
    if (choices.Count > 1) choices.Insert(0, ("", $"All ({choices.Count})"));
    if (!_partChoices.SequenceEqual(choices))
    {
      _partChoices = choices.ToArray();
      _parts.DataStore = choices.Select(choice => new ListItem { Key = choice.Key, Text = choice.Label }).ToArray();
    }
    _parts.SelectedIndex = choices.Count == 0 ? -1 : Math.Max(0, choices.FindIndex(choice => choice.Key == _focusedPartKey));
  }

  private void RefreshCustomRows(IReadOnlyList<JsonObject>? records = null)
  {
    if (_doc == null || !_customValid) { _grid.DataStore = Array.Empty<FieldRow>(); _delete.Enabled = false; return; }
    records ??= CurrentTargets().Select(target => _records?.GetValueOrDefault(target.Key)?.Custom).OfType<JsonObject>().ToList();
    var keys = records.SelectMany(data => data.Select(field => field.Key)).Distinct(StringComparer.Ordinal)
      .OrderBy(key => key, StringComparer.CurrentCultureIgnoreCase);
    string search = _search.Text ?? "";
    var rows = keys.Select(key => new FieldRow(key, Common(records,
      data => data[key] == null ? PartDataStore.MixedValue : PartDataStore.Text(data[key]))))
      .Where(row => search.Length == 0 || row.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
        || row.Value.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
    _grid.DataStore = rows;
    _delete.Enabled = false;
  }

  private void Apply(bool custom, Action<JsonObject> edit) => Apply(custom, (_, data) => edit(data));

  private void Apply(bool custom, Action<PartDataTarget, JsonObject> edit)
  {
    Run(() =>
    {
      if (_updating || _doc == null || (custom ? !_customValid : !_nestValid)) return;
      var targets = CurrentTargets().ToDictionary(target => target.Key);
      PartDataStore.Write(_doc, targets.Values.ToArray(), custom, (key, data) => edit(targets[key], data),
        custom ? "Properties+ Part Fields" : "Properties+ Part Nesting");
      _records = null;
      RefreshRecords();
    });
  }

  private void Run(Action action)
  {
    if (Loading) return;
    try { action(); }
    catch (Exception ex)
    {
      Log.Write("PartData", ex.Message);
      _records = null;
      try { RefreshRecords(); } catch (Exception refreshError) { Log.Write("PartData", refreshError.Message); }
      _error.Text = ex.Message; _error.Visible = true;
    }
  }

  private void AddField()
  {
    if (!_customValid) return;
    var key = new TextBox { Width = 180 };
    var value = new TextArea { Height = 75, Width = 180, AcceptsReturn = true };
    if (!EditDialog("New Part Field", new[] { ("Key", (Control)key), ("Value", (Control)value) })) return;
    string name = key.Text.Trim();
    PartDataStore.ValidateKey(name);
    Apply(true, data =>
    {
      if (data.ContainsKey(name)) throw new InvalidOperationException($"Field '{name}' already exists on a targeted part.");
      data[name] = value.Text ?? "";
    });
  }

  private void DeleteFields()
  {
    var names = _grid.SelectedItems.OfType<FieldRow>().Select(row => row.Key).ToArray();
    if (names.Length == 0) return;
    Apply(true, data => { foreach (string name in names) data.Remove(name); });
  }

  private void CommitCell(GridViewCellEventArgs e)
  {
    if (_updating || e.Item is not FieldRow row || _doc?.RuntimeSerialNumber != _editingDocSerial
      || !TargetKeys().SequenceEqual(_editingTargets)) return;
    if (e.Column == 0 && row.Key != _editingKey)
    {
      string name = row.Key.Trim();
      PartDataStore.ValidateKey(name);
      Apply(true, data =>
      {
        if (!data.ContainsKey(_editingKey)) return;
        if (data.ContainsKey(name)) throw new InvalidOperationException($"Field '{name}' already exists.");
        var value = data[_editingKey]; data.Remove(_editingKey); data[name] = value;
      });
    }
    else if (e.Column == 1 && row.Value != _editingValue)
      Apply(true, data => data[_editingKey] = row.Value ?? "");
    else RefreshCustomRows();
  }

  private void ResetNesting()
  {
    if (_doc == null || !HasParts) return;
    PartDataStore.ResetNest(_doc, CurrentTargets());
    _records = null; RefreshRecords();
  }

  private void CommitName()
  {
    if (_updating || !_nameDirty || _doc == null || CurrentTargets().Count != 1) return;
    _nameDirty = false;
    PartDataStore.Rename(_doc, CurrentTargets()[0].Key, _name.Text);
    _records = null;
    RefreshRecords();
  }

  private static bool EditDialog(string title, IEnumerable<(string Label, Control Field)> fields)
  {
    var dialog = new Dialog<bool> { Title = title, Resizable = false, Padding = 10 };
    var table = new TableLayout { Spacing = new Size(6, 5) };
    foreach (var field in fields) table.Rows.Add(Row(field.Label, field.Field));
    var ok = new Button { Text = "OK" }; var cancel = new Button { Text = "Cancel" };
    ok.Click += (_, _) => dialog.Close(true); cancel.Click += (_, _) => dialog.Close(false);
    dialog.DefaultButton = ok; dialog.AbortButton = cancel;
    dialog.Content = new StackLayout { Spacing = 8, Items = { table,
      new StackLayout { Orientation = Orientation.Horizontal, HorizontalContentAlignment = HorizontalAlignment.Right,
        Spacing = 5, Items = { ok, cancel } } } };
    return dialog.ShowModal(Rhino.UI.RhinoEtoApp.MainWindow);
  }

  private static bool IsMaterialManagerAvailable()
  {
    var info = Rhino.PlugIns.PlugIn.GetPlugInInfo(new Guid("2607512e-a1fc-4cf9-9329-a293431437a0"));
    return info != null && (info.IsLoaded || !info.IsLoadProtected(out _))
      && Rhino.Commands.Command.LookupCommandId("vMaterialManager", true) != Guid.Empty;
  }

  private void OpenMaterialManager(MaterialEditor editor, PartFieldCatalog.Field field)
  {
    if (_doc == null) return;
    if (RhinoApp.InCommand > 0)
      throw new InvalidOperationException("Finish the current Rhino command before opening the material manager.");
    if (!IsMaterialManagerAvailable())
      throw new InvalidOperationException("vMaterialManager is unavailable. Install or enable a vTools version that includes it.");
    if (!RhinoApp.RunScript("_vMaterialManager", false))
      throw new InvalidOperationException("Rhino could not open vMaterialManager.");
    editor.SwatchesRequested = false;
    RefreshMaterialChoices(editor, field);
  }

  private void EditVectorGroup(PartFieldCatalog.Field definition)
  {
    if (_doc == null || CurrentTargets().Count != 1)
      throw new InvalidOperationException("Choose one part to edit " + definition.Label.ToLowerInvariant() + ".");
    var data = PartDataStore.ReadNest(PartDataStore.ReadRaw(_doc, PartDataStore.NestSection, CurrentTargets()[0]));
    var boxes = new Dictionary<string, TextBox>();
    foreach (var vector in definition.Vectors)
    {
      string key = vector.Key;
      boxes[key] = new TextBox { Width = 190, PlaceholderText = "Default",
        Text = data[key] is JsonArray coordinates ? string.Join(", ", coordinates.Select(item => PartDataStore.FiniteNumber(item, key)
          .ToString("G12", CultureInfo.InvariantCulture))) : "", ToolTip = "X, Y, Z in the part's local frame; empty restores the default" };
    }
    if (!EditDialog(definition.Label, definition.Vectors.Select(vector => (vector.Label, (Control)boxes[vector.Key])))) return;
    var values = new Dictionary<string, JsonArray?>();
    foreach (var field in boxes)
    {
      if (string.IsNullOrWhiteSpace(field.Value.Text)) { values[field.Key] = null; continue; }
      string[] components = field.Value.Text.Split(',');
      if (components.Length != 3 || components.Any(value => !double.TryParse(value.Trim(), NumberStyles.Float,
        CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number)))
        throw new InvalidOperationException("Enter three finite coordinates separated by commas.");
      string original = data[field.Key] is JsonArray originalVector ? string.Join(", ", originalVector.Select(item =>
        PartDataStore.FiniteNumber(item, field.Key).ToString("G12", CultureInfo.InvariantCulture))) : "";
      values[field.Key] = field.Value.Text == original ? JsonNode.Parse(data[field.Key]!.ToJsonString())!.AsArray()
        : new JsonArray(components.Select(value => (JsonNode?)JsonValue.Create(double.Parse(value,
          CultureInfo.InvariantCulture))).ToArray());
    }
    var paired = definition.Vectors.Where(vector => vector.Paired).Select(vector => values[vector.Key] != null).Distinct();
    if (paired.Count() > 1)
      throw new InvalidOperationException("Fill in the paired coordinates together, or leave them all empty.");
    Apply(false, record => { foreach (var field in values) record[field.Key] = field.Value == null ? null
      : JsonNode.Parse(field.Value.ToJsonString()); });
  }

  private void LoadMaterials(MaterialEditor editor, PartFieldCatalog.Field field, IReadOnlyList<JsonObject> records)
  {
    editor.Presets.Clear();
    bool sharedLibraryLoaded = LoadSharedMaterialRecipes(editor) || LoadMaterialPresets(editor, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
      "vTools", "materials.json"), sharedLibrary: true);
    try
    {
      if (!sharedLibraryLoaded)
      {
        string? directory = VToolsApi.Current?.Directory;
        string? path = directory == null ? null : Path.Combine(directory, "vTools.config.json");
        LoadMaterialPresets(editor, path, sharedLibrary: false);
      }
    }
    catch (Exception ex) { Log.Write("PartData", $"Material presets unavailable: {ex.Message}"); }
    foreach (var data in records)
      if (field.RecipeKey is {} recipeKey && data[recipeKey] is JsonObject recipe && recipe["Name"] is JsonValue value && value.TryGetValue<string>(out string? name))
        editor.Presets.TryAdd(name, PartDataStore.Clone(recipe));
    var choices = editor.Presets.Keys.Concat(records.Select(data => field.Read(data)?.GetValue<string>() ?? ""))
      .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
      .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
      .Select(name => new PartMaterialChoice(name, LinkedMaterialDescription(editor, name), MaterialSwatch(editor, name))).ToArray();
    if (!editor.Choices.SequenceEqual(choices))
    {
      editor.Choices = choices;
      editor.Input.DataStore = choices;
    }
    RequestMaterialSwatches(editor);
  }

  private static int? MaterialSwatch(MaterialEditor editor, string name) => editor.Swatches.TryGetValue(name, out int color) ? color :
    editor.Presets.TryGetValue(name, out var recipe) && recipe["ColorArgb"] is JsonValue value && value.TryGetValue<int>(out int stored) ? stored : null;

  private static void RefreshSelectedMaterialSwatch(MaterialEditor editor)
  {
    if (editor.Input.IsDisposed || editor.PopupOpen) return;
    string? name = editor.Input.Text;
    editor.SelectedSwatch.Argb = string.IsNullOrWhiteSpace(name) || name == PartDataStore.MixedValue
      ? null : MaterialSwatch(editor, name);
  }

  private void RequestMaterialSwatches(MaterialEditor editor)
  {
    if (editor.SwatchesRequested || editor.Choices.Length == 0) return;
    var read = VToolsApi.Current?.Swatches;
    if (read == null) return;
    editor.SwatchesRequested = true;
    int requestId = ++editor.SwatchRequestId;
    var app = Application.Instance;
    _ = LoadAsync();

    async Task LoadAsync()
    {
      try
      {
        var colors = await read().ConfigureAwait(false);
        app.AsyncInvoke(() =>
        {
          if (editor.Input.IsDisposed || requestId != editor.SwatchRequestId) return;
          editor.Swatches = colors;
          Run(() => PublishMaterialSwatches(editor));
        });
      }
      catch (Exception ex) { Log.Write("PartData", $"Material swatches unavailable: {ex.GetBaseException().Message}"); }
    }
  }

  private void PublishMaterialSwatches(MaterialEditor editor)
  {
    if (_updating || editor.Input.IsDisposed || editor.PopupOpen) return;
    RefreshSelectedMaterialSwatch(editor);
    var choices = editor.Choices.Select(row =>
    {
      int? color = MaterialSwatch(editor, row.Name);
      return color == row.SwatchArgb ? row : new PartMaterialChoice(row.Name, row.CatalogDescription, color);
    }).ToArray();
    if (editor.Choices.SequenceEqual(choices)) return;
    string text = editor.Input.Text;
    _updating = true;
    try
    {
      editor.Choices = choices;
      editor.Input.DataStore = choices;
      editor.Input.Text = text;
    }
    finally { _updating = false; }
  }

  private static bool LoadSharedMaterialRecipes(MaterialEditor editor)
  {
    try
    {
      if (VToolsApi.Current?.MaterialRecipes?.Invoke() is not string json || JsonNode.Parse(json) is not JsonArray presets) return false;
      foreach (var recipe in presets.OfType<JsonObject>())
        if (recipe["Name"]?.GetValue<string>() is { Length: > 0 } name) editor.Presets.TryAdd(name, PartDataStore.Clone(recipe));
      return true;
    }
    catch (Exception ex) { Log.Write("PartData", $"Shared material recipes unavailable: {ex.GetBaseException().Message}"); return false; }
  }

  private bool LoadMaterialPresets(MaterialEditor editor, string? path, bool sharedLibrary)
  {
    if (path == null || !File.Exists(path)) return false;
    try
    {
      if (new FileInfo(path).Length > 1048576)
        throw new InvalidDataException("The material library exceeds its size limit.");
      var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
        ?? throw new InvalidDataException("The material library must contain a JSON object.");
      if (sharedLibrary && PartDataStore.Number(root, "version") != 1)
        throw new InvalidDataException("The material library version is not supported.");
      var section = sharedLibrary ? root : root["vNest"] as JsonObject;
      if (section == null) return false;
      if (section["materialPresets"] == null) return true;
      if (section["materialPresets"] is not JsonArray presets)
        throw new InvalidDataException("The material preset list must contain a JSON array.");
      foreach (var node in presets.OfType<JsonObject>())
      {
        try
        {
          string name = PartDataStore.NormalizeMaterial(node["name"]?.GetValue<string>() ?? "");
          if (name.Length == 0 || name.Equals("Custom", StringComparison.OrdinalIgnoreCase)) continue;
          var recipe = new JsonObject { ["Name"] = name, ["Width"] = PartDataStore.Number(node, "width"),
            ["Gap"] = PartDataStore.Number(node, "gap"),
            ["GrainDeviation"] = node["grainDeviation"] == null ? 0 : PartDataStore.Number(node, "grainDeviation") };
          if ((node["grain"] ?? section["grain"]) is { } grain)
          {
            string mode = grain.GetValue<string>();
            int index = Array.FindIndex(new[] { "Auto", "Force", "On", "Off" },
              value => value.Equals(mode, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new InvalidDataException("Unknown material grain mode.");
            recipe["Grain"] = index;
          }
          foreach (var field in new[] { ("obeyGrain", "ObeyGrain"), ("allowReverse", "AllowReverse") })
            if ((node[field.Item1] ?? section[field.Item1]) is { } value)
              recipe[field.Item2] = value.GetValue<bool>();
          if (ReadPatternSmithReference(node["patternSmith"], lowerCase: true) is {} reference)
            recipe["PatternSmith"] = reference;
          if (node["colorArgb"] is JsonValue color && color.TryGetValue<int>(out int argb))
            recipe["ColorArgb"] = argb;
          var record = PartDataStore.Defaults();
          record["Recipe"] = recipe;
          PartDataStore.ValidateNest(record);
          editor.Presets.TryAdd(name, PartDataStore.Clone(recipe));
        }
        catch (Exception ex) { Log.Write("PartData", $"Skipping invalid material preset: {ex.Message}"); }
      }
      return true;
    }
    catch (Exception ex) { Log.Write("PartData", $"Material presets unavailable ({Path.GetFileName(path)}): {ex.Message}"); }
    return false;
  }

  private static JsonObject? ReadPatternSmithReference(JsonNode? node, bool lowerCase = false)
  {
    if (node is not JsonObject source) return null;
    string Text(string field) => source[lowerCase ? char.ToLowerInvariant(field[0]) + field[1..] : field]
      is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    string id = Text("Id"), name = Text("Name"), catalog = Text("Catalog");
    return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(catalog)
      ? null : new JsonObject { ["Id"] = id, ["Name"] = name, ["Group"] = Text("Group"), ["Catalog"] = catalog };
  }

  private static string? LinkedMaterialDescription(MaterialEditor editor,string? name)=>
    editor.Presets.TryGetValue(name??string.Empty,out var recipe)&&ReadPatternSmithReference(recipe["PatternSmith"]) is {} reference?
      $"PatternSmith: {reference["Name"]!.GetValue<string>()}\n{reference["Group"]!.GetValue<string>()}\nID: {reference["Id"]!.GetValue<string>()}":null;

  private void RefreshMaterialChoices(MaterialEditor editor, PartFieldCatalog.Field field)
  {
    if (_updating || editor.PopupOpen || _doc == null || !_nestValid) return;
    string text = editor.Input.Text;
    bool wasUpdating = _updating;
    _updating = true;
    try
    {
      LoadMaterials(editor, field, CurrentTargets().Select(target => PartDataStore.ReadNest(
        PartDataStore.ReadRaw(_doc, PartDataStore.NestSection, target))).ToList());
      editor.Input.Text = text;
      RefreshSelectedMaterialSwatch(editor);
    }
    finally { _updating = wasUpdating; }
  }

  private void OnUserStringChanged(object? sender, RhinoDoc.UserStringChangedArgs e)
  {
    if (_doc?.RuntimeSerialNumber == e.Document.RuntimeSerialNumber
      && (e.Key.StartsWith(PartDataStore.NestSection, StringComparison.Ordinal)
        || e.Key.StartsWith(PartDataStore.CustomSection, StringComparison.Ordinal)
        || e.Key.StartsWith(PartDataStore.NamesSection, StringComparison.Ordinal)))
    {
      string key = e.Key[(e.Key.LastIndexOf('\\') + 1)..];
      _membership.RecordChanged(key);
      bool current = _targets.Any(target => target.Key == key || target.LegacyKeys.Contains(key));
      if (!Loading && !current && _selection.Count == 0) return;
      if (Loading || !current) InvalidateTargets(false);
      _records = null;
      QueueRefresh();
    }
  }

  internal bool InvalidateObject(RhinoObject? obj, bool tracked, int[]? previousGroups)
  {
    if (obj == null) _membership.Clear();
    else
    {
      var groups = obj.IsDeleted ? [] : obj.Attributes.GetGroupList() ?? [];
      _membership.Invalidate(obj.Id, groups, previousGroups);
      if (!tracked && !Loading && !_targets.Any(t => t.Members.Contains(obj.Id))
        && !groups.Any(_snapshot.Groups.Contains) && previousGroups?.Any(_snapshot.Groups.Contains) != true) return false;
    }
    InvalidateTargets(false);
    return _started && _selection.Count != 0;
  }

  internal void CommandEnded()
  {
    foreach (var refresh in _fieldAvailability) refresh();
    if (_partFields.RefreshSchema()) { InvalidateTargets(false); QueueRefresh(); }
  }

  private void QueueRefresh()
  {
    if (_started && _doc != null) RefreshRequested?.Invoke(_doc);
  }
}
