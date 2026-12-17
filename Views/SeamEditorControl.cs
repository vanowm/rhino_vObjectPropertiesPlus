using System.Globalization;
using System.Text.Json;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using vObjectPropertiesPlus.Helpers;

namespace vObjectPropertiesPlus.Views;

internal sealed class SeamEditorControl : Panel
{
  private const int LabelWidth = 67; // Width in layout pixels for the seam field captions.
  private const int RowSpacing = 3; // Spacing in layout pixels between seam settings.
  private const int IconButtonWidth = 28; // Width in layout pixels for the icon-only Flip Side button.
  private const bool DefaultWholePart = false; // false changes picked edge widths; true changes every edge on a linked boundary.
  private readonly TextBox _width = new() { ToolTip = "Allowance width in drawing units. Press Enter or leave the field to rebuild a linked seam." };
  private readonly TextBox _angle = new() { ToolTip = "Maximum corner angle to chamfer, in degrees" };
  private readonly CheckBox _chamfer = new() { Text = "Chamfer", ThreeState = true, ToolTip = "Clip corners up to the angle shown. Mixed keeps each allowance's setting." };
  private readonly Button _flip = new() { Width = IconButtonWidth, ToolTip = "Flip side of the selected open seam allowances" };
  private readonly CheckBox _wholePart = new() { Text = "Whole part", Checked = DefaultWholePart, ToolTip = "Include all edges of each selected seam" };
  private readonly Label _stateLabel = new();
  private readonly Label _message = new() { Wrap = WrapMode.Word, Visible = false };
  private readonly Button _layer = new() { ToolTip = "Choose the seam output layer" };
  private readonly Button _enable = new() { Text = "Enable", ToolTip = "Add a seam allowance to unlinked curves" };
  private readonly Button _apply = new() { Text = "Apply", ToolTip = "Apply only the edited settings" };
  private readonly Button _detach = new() { Text = "Detach", ToolTip = "Keep the allowance but stop following its source" };
  private readonly Button _reattach = new() { Text = "Reattach", ToolTip = "Rebuild a detached allowance and resume tracking" };
  private readonly Button _remove = new() { Text = "Remove", ToolTip = "Delete the allowance and keep the source curves" };
  private RhinoDoc? _doc;
  private Guid[] _ids = [];
  private string? _layerPath;
  private string? _stateJson;
  private SelectionState? _state;
  private Func<RhinoDoc, Guid[], string>? _read;
  private Func<RhinoDoc, Guid[], IEnumerable<string?>>? _readSteps;
  private Func<RhinoDoc, Guid[], string, string, string>? _write;
  private Func<RhinoDoc, string, string?>? _pickLayer;
  private bool _busy;
  private const int RecentLimit = 4;
  private readonly Queue<(Guid[] Ids, string Json)> _recent = [];

  private sealed record SelectionState(int Available, int Attached, int Detached, bool Open,
    double? Width, bool? Chamfer, double? Angle, string? Layer, bool? CanFlip = null);
  private sealed record EditResult(int Changed, string Message);

  internal SeamEditorControl(Image? flipIcon)
  {
    _flip.Image = flipIcon;
    _flip.Text = flipIcon == null ? "\u21C4" : string.Empty;
    var angle = new TableLayout
    {
      Spacing = new Size(4, 0),
      Rows = { new TableRow(new TableCell(_angle, true), new TableCell(new Label { Text = "\u00B0", VerticalAlignment = VerticalAlignment.Center })) }
    };
    var settings = new TableLayout
    {
      Spacing = new Size(4, RowSpacing),
      Rows =
      {
        Setting("Width", _width),
        Setting("Layer", _layer),
        new TableRow(new TableCell(_chamfer), new TableCell(angle, true))
      }
    };
    Content = new StackLayout
    {
      Padding = new Padding(4, 0, 4, 4),
      Spacing = RowSpacing,
      HorizontalContentAlignment = HorizontalAlignment.Stretch,
      Items =
      {
        _stateLabel,
        settings,
        Row(_wholePart),
        Row(_enable, _apply, _remove),
        Row(_detach, _reattach, _flip),
        _message
      }
    };
    _width.LostFocus += (_, _) => CommitWidth();
    _width.KeyDown += (_, e) =>
    {
      if (_stateJson == null || _state is not { Attached: > 0 } state) return;
      if (e.KeyData == Keys.Enter)
      {
        e.Handled = true;
        CommitWidth();
      }
      else if (e.KeyData == Keys.Escape && _width.Text != Format(state.Width))
      {
        e.Handled = true;
        _width.Text = Format(state.Width);
      }
    };
    _chamfer.CheckedChanged += (_, _) => UpdateChamferAngle();
    _flip.Click += (_, _) => ExecuteRequest("Apply", "{\"Flip\":true}", refreshFields: false);
    _layer.Click += (_, _) => ChooseLayer();
    foreach (var button in new[] { _enable, _apply, _remove, _detach, _reattach })
      button.Click += (_, _) => Execute(button.Text);
  }

  private static TableRow Setting(string caption, Control control) =>
    new(new TableCell(new Label { Text = caption, Width = LabelWidth }), new TableCell(control, true));

  private TableLayout Row(params Control[] controls)
  {
    var row = new TableRow(controls.Select(control => new TableCell(control, control != _flip)));
    return new TableLayout { Spacing = new Size(4, RowSpacing), Rows = { row } };
  }

  internal SectionWork Discovery { get; } = new("Seam");

  internal void InvalidateSelection()
  {
    _recent.Clear();
    if (Discovery.Pending) Discovery.Request(RefreshDeferredAsync);
  }

  private void LoadSelection()
  {
    foreach (var cached in _recent)
    {
      if (!_ids.AsSpan().SequenceEqual(cached.Ids)) continue;
      Refresh(snapshot: cached.Json);
      return;
    }
    Discovery.Request(RefreshDeferredAsync);
  }

  internal bool Update(RhinoDoc? doc, IReadOnlyList<RhinoObject> objects)
  {
    if (_busy) return _ids.Length > 0 && _read != null;
    Discovery.Cancel();
    if (doc?.RuntimeSerialNumber != _doc?.RuntimeSerialNumber) _recent.Clear();
    var ids = objects.Where(obj => obj.ObjectType == ObjectType.Curve).Select(obj => obj.Id).Distinct().Order().ToArray();
    if (!ReferenceEquals(doc, _doc) || !_ids.SequenceEqual(ids))
    {
      _stateJson = null;
      _state = null;
      _message.Visible = false;
    }
    _doc = doc;
    _ids = ids;
    if (doc == null || ids.Length == 0 || !Connect()) return false;
    LoadSelection();
    return true;
  }

  private async Task RefreshDeferredAsync(Func<Task> checkpoint)
  {
    if (_doc == null) return;
    try
    {
      string? json = null;
      if (_readSteps != null)
      {
        foreach (var step in _readSteps(_doc, _ids))
        {
          if (step != null) json = step;
          await checkpoint();
        }
      }
      Refresh(snapshot: json);
    }
    catch (OperationCanceledException) { throw; }
    catch (Exception ex) { ShowError(ex); }
  }

  private bool Connect()
  {
    var tools = VToolsApi.Current;
    _read = tools?.Seam;
    _readSteps = tools?.SeamSteps;
    _write = tools?.EditSeam;
    _pickLayer = tools?.PickLayer;
    return _read != null && _write != null && _pickLayer != null;
  }

  private void Refresh(bool force = false, bool preserveOtherEdits = false, string? snapshot = null)
  {
    if (_doc == null || _read == null || _ids.Length == 0 || _busy) return;
    try
    {
      string json = snapshot ?? _read(_doc, _ids);
      var state = JsonSerializer.Deserialize<SelectionState>(json);
      if (state == null) return;
      // Unlinked curves use live vSeam defaults, not a saved allowance.
      if (state.Attached + state.Detached > 0 && !_recent.Any(item => _ids.AsSpan().SequenceEqual(item.Ids)))
      {
        if (_recent.Count == RecentLimit) _recent.Dequeue();
        _recent.Enqueue((_ids, json));
      }
      if (!force && json == _stateJson) return;
      var previous = preserveOtherEdits ? _state : null;
      bool keepAngle = previous != null && _angle.Text != Format(previous.Angle);
      bool keepLayer = previous != null && _layerPath != previous.Layer;
      bool keepChamfer = previous != null && _chamfer.Checked != previous.Chamfer;
      _state = state;
      _stateJson = json;
      _stateLabel.Text = _state.Attached + " linked" + (_state.Detached > 0 ? $" | {_state.Detached} detached" : "");
      _width.Text = Format(_state.Width);
      if (!keepAngle) _angle.Text = Format(_state.Angle);
      _width.PlaceholderText = _state.Width == null ? "Varies" : "";
      _angle.PlaceholderText = _state.Angle == null ? "Varies" : "";
      if (!keepLayer) _layerPath = _state.Layer;
      _layer.Text = _layerPath ?? "Varies";
      if (!keepChamfer) _chamfer.Checked = _state.Chamfer;
      UpdateChamferAngle();
      _flip.Enabled = _state.CanFlip ?? (_state.Attached > 0 && _state.Open);
      _enable.Enabled = _state.Available > 0;
      _apply.Enabled = _detach.Enabled = _state.Attached > 0;
      _reattach.Enabled = _state.Detached > 0;
      _remove.Enabled = _state.Attached + _state.Detached > 0;
      _wholePart.Enabled = _remove.Enabled;
    }
    catch (Exception ex) { ShowError(ex); }
  }

  private void UpdateChamferAngle() => _angle.Enabled = _chamfer.Checked != false;

  private static string Format(double? value) => value?.ToString("G", CultureInfo.CurrentCulture) ?? "";

  private void CommitWidth()
  {
    if (Discovery.Pending || _busy || _stateJson == null || _state is not { Attached: > 0 } state) return;
    var saved = Format(state.Width);
    if (_width.Text == saved) return;
    if (!TryRead(_width, state.Width, out var width) || width is < 0)
    {
      _width.Text = saved;
      ShowMessage("Enter a seam width of zero or greater.");
      return;
    }
    if (width == null || width == state.Width)
    {
      _width.Text = saved;
      return;
    }
    string request = JsonSerializer.Serialize(new { Width = width, WholeBoundary = _wholePart.Checked == true });
    var result = ExecuteRequest("Apply", request, refreshFields: false);
    _width.Text = saved;
    if (result is { Changed: > 0 }) Refresh(force: true, preserveOtherEdits: true);
  }

  private void ChooseLayer()
  {
    if (_doc == null || _pickLayer == null || _busy) return;
    _busy = true;
    try
    {
      var path = _pickLayer(_doc, _layerPath ?? "");
      if (path == null) return;
      _layer.Text = _layerPath = path;
    }
    catch (Exception ex) { ShowError(ex); }
    finally { _busy = false; }
  }

  private void Execute(string action)
  {
    if (_doc == null || _state == null || _write == null || _busy) return;
    bool settings = action is "Enable" or "Reattach" or "Apply";
    bool validWidth = TryRead(_width, _state.Width, out var width);
    double? angle = _state.Angle;
    bool validAngle = !_angle.Enabled || TryRead(_angle, _state.Angle, out angle);
    if (!validWidth || !validAngle)
    {
      if (settings) { ShowMessage("Enter valid numbers for Width and Angle."); return; }
    }
    string request = JsonSerializer.Serialize(new
    {
      Width = !settings || width == _state.Width ? null : width,
      Angle = !settings || angle == _state.Angle ? null : angle,
      Chamfer = settings && _chamfer.Checked != _state.Chamfer ? _chamfer.Checked : null,
      Layer = settings && _layerPath != _state.Layer ? _layerPath : null,
      WholeBoundary = _wholePart.Checked == true
    });
    ExecuteRequest(action, request);
  }

  private EditResult? ExecuteRequest(string action, string request, bool refreshFields = true)
  {
    if (_doc == null || _state == null || _write == null || _busy) return null;
    _busy = true;
    try
    {
      InvalidateSelection();
      var result = JsonSerializer.Deserialize<EditResult>(_write(_doc, _ids, action, request));
      if (result == null) return null;
      ShowMessage(result.Message);
      if (result.Changed > 0 && refreshFields)
      {
        _busy = false;
        Refresh(force: true);
      }
      return result;
    }
    catch (Exception ex) { ShowError(ex); return null; }
    finally { _busy = false; }
  }

  private static bool TryRead(TextBox box, double? original, out double? value)
  {
    value = original;
    if (string.IsNullOrWhiteSpace(box.Text)) return true;
    if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) ||
      !double.IsFinite(number)) return false;
    value = number;
    return true;
  }

  private void ShowError(Exception ex)
  {
    Log.Write("Seam", ex.ToString());
    ShowMessage(ex.Message);
  }

  private void ShowMessage(string message)
  {
    _message.Text = message;
    _message.Visible = message.Length > 0;
  }
}
