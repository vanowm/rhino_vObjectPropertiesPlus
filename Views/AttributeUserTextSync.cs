using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.DocObjects;
using Rhino.UI;
using Rhino.UI.Controls;
using Rhino.UI.ObjectProperties;
using vObjectPropertiesPlus.Helpers;

namespace vObjectPropertiesPlus.Views;

internal sealed class AttributeUserTextSync
{
  private const int SyncColumnWidth = 24;
  private const string SyncAllTip = "Sync all: fill missing keys with a single shared value; leave existing values unchanged.";
  private readonly UserStringsPanelControl _panel;
  private readonly Image? _icon;
  private readonly ImageButton _allButton;
  private readonly GridColumn _column;
  private readonly Action _refresh;
  private RhinoDoc? _doc;
  private Guid[] _ids = Array.Empty<Guid>();
  private Dictionary<string, KeyValues> _keys = new(StringComparer.OrdinalIgnoreCase);
  private bool _toolbarAttached;

  internal sealed record Target(IReadOnlyDictionary<string, string> Values, bool Writable);

  internal sealed class KeyValues
  {
    internal HashSet<string> Values { get; } = new(StringComparer.Ordinal);
    internal bool MissingOnWritable { get; set; }
    internal bool CanSyncAll => MissingOnWritable && Values.Count == 1;
    internal bool CanSyncRow(int writableCount) => writableCount > 0 && (CanSyncAll || Values.Count > 1);
  }

  private sealed record SelectionItem(RhinoObject Object, Target Text);
  private int _writableCount;

  internal AttributeUserTextSync(UserStringsPanelControl panel, Image? icon, Action refresh)
  {
    _panel = panel;
    _icon = icon;
    _refresh = refresh;
    _allButton = NewButton(icon);
    _allButton.ToolTip = SyncAllTip;
    _allButton.Visible = false;
    _allButton.Click += (_, _) => QueueSync(null);
    _column = new GridColumn
    {
      Width = SyncColumnWidth, MinWidth = SyncColumnWidth, MaxWidth = SyncColumnWidth,
      HeaderToolTip = "Synchronize this key across selected objects", Visible = false,
      Editable = false, Resizable = false, Sortable = false,
      DataCell = new CustomCell
      {
        CreateCell = _ =>
        {
          var button = NewButton(_icon);
          button.Click += (_, _) => { if (button.Tag is string key) QueueSync(key); };
          return button;
        },
        ConfigureCell = (e, control) =>
        {
          if (control is not ImageButton button) return;
          string? key = e.Item is UserStringItem { IsBlockAttribute: false, Key.Length: > 0 } row ? row.Key : null;
          bool found = key != null && _keys.TryGetValue(key, out _);
          button.Tag = found ? key : null;
          button.Visible = found;
          var entry = found ? _keys[key!] : null;
          button.Enabled = entry?.CanSyncRow(_writableCount) == true;
          button.ToolTip = entry == null ? null : entry.Values.Count > 1
            ? "Choose the value to apply to all selected objects"
            : entry.CanSyncAll ? "Copy this value to selected objects missing this key" : "Already synchronized";
        }
      }
    };
    AttachControls();
    panel.LoadComplete += (_, _) => AttachControls();
  }

  private static ImageButton NewButton(Image? icon) => new()
  {
    Image = icon, Size = new Size(16, 16), MaskImageWithBackgroundColorWhenDisabled = true
  };

  private void AttachControls()
  {
    if (_panel.Grid is { } grid && !grid.Columns.Contains(_column))
      grid.Columns.Add(_column);
    if (_toolbarAttached) return;
    var row = FindToolbar(_panel.Content);
    if (row is RhinoButtonRow buttons) buttons.AddButton(_allButton);
    else if (row is ControlGridLayout layout) layout.Items.Add(_allButton);
    else return;
    _toolbarAttached = true;
  }

  private static Control? FindToolbar(Control? root)
  {
    if (root is RhinoButtonRow or ControlGridLayout) return root;
    return root is Container container ? container.Children.Select(FindToolbar).FirstOrDefault(child => child != null) : null;
  }

  internal void Clear()
  {
    _doc = null;
    _ids = [];
    _keys.Clear();
    _writableCount = 0;
    UpdateButtons(false);
  }

  internal async Task UpdateAsync(RhinoDoc doc, SelectionSnapshot selection, Func<Task> checkpoint)
  {
    bool multiple = selection.Ids.Count > 1;
    var targets = new List<Target>();
    if (multiple)
    {
      foreach (var obj in selection.Objects.DistinctBy(obj => obj.Id))
      {
        targets.Add(ReadText(obj));
        await checkpoint();
      }
    }
    var keys = Describe(targets);
    await checkpoint();
    _doc = doc;
    _ids = multiple ? selection.Ids.ToArray() : [];
    _writableCount = targets.Count(item => item.Writable);
    _keys = keys;
    UpdateButtons(multiple);
  }

  private void UpdateButtons(bool multiple)
  {
    AttachControls();
    if (_column.Visible != multiple) _column.Visible = multiple;
    if (_allButton.Visible != multiple) _allButton.Visible = multiple;
    _allButton.Enabled = _keys.Values.Any(key => key.CanSyncAll);
  }

  private static Target ReadText(RhinoObject obj)
  {
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (obj.Attributes.UserStringCount > 0)
    {
      var userText = obj.Attributes.GetUserStrings();
      foreach (string? key in userText)
        if (!string.IsNullOrEmpty(key))
          values[key] = userText[key] ?? string.Empty;
    }
    return new Target(values, !obj.IsDeleted && !obj.IsLocked && !obj.IsReference);
  }

  internal static Dictionary<string, KeyValues> Describe(IReadOnlyList<Target> targets)
  {
    var keys = new Dictionary<string, KeyValues>(StringComparer.OrdinalIgnoreCase);
    int writableCount = targets.Count(target => target.Writable);
    var presentOnWritable = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var target in targets)
    {
      foreach (var (key, value) in target.Values)
      {
        if (!keys.TryGetValue(key, out var entry))
          keys[key] = entry = new KeyValues();
        entry.Values.Add(value);
        if (target.Writable)
          presentOnWritable[key] = presentOnWritable.GetValueOrDefault(key) + 1;
      }
    }
    foreach (var (key, entry) in keys)
      entry.MissingOnWritable = presentOnWritable.GetValueOrDefault(key) < writableCount;
    return keys;
  }

  internal static bool NeedsWrite(Target target, string key, string value, bool missingOnly) =>
    target.Writable && (!target.Values.TryGetValue(key, out var existing)
      || !missingOnly && !string.Equals(existing, value, StringComparison.Ordinal));

  private void QueueSync(string? key)
  {
    var doc = _doc;
    var ids = _ids;
    if (doc == null || ids.Length < 2) return;
    Application.Instance.AsyncInvoke(() =>
    {
      try { Sync(doc, ids, key); }
      catch (Exception ex)
      {
        Log.Write("AttributeSync", ex.ToString());
        RhinoApp.WriteLine($"Properties+: attribute sync failed: {ex.Message}");
      }
    });
  }

  private bool ScopeUnchanged(RhinoDoc doc, Guid[] ids) => !_panel.IsDisposed && RhinoApp.InCommand == 0
    && _doc?.RuntimeSerialNumber == doc.RuntimeSerialNumber && _ids.ToHashSet().SetEquals(ids);

  private static SelectionItem[] ReadSelection(RhinoDoc doc, Guid[] ids) => ids
    .Select(id => doc.Objects.FindId(id)).OfType<RhinoObject>().Where(obj => !obj.IsDeleted && obj.IsSelected(true) > 0)
    .Select(obj => new SelectionItem(obj, ReadText(obj))).ToArray();

  private void Sync(RhinoDoc doc, Guid[] ids, string? key)
  {
    if (!ScopeUnchanged(doc, ids)) return;
    var objects = ReadSelection(doc, ids);
    if (objects.Length != ids.Length) return;
    var keys = Describe(objects.Select(item => item.Text).ToArray());
    bool missingOnly = key == null;
    Dictionary<string, string> values;
    if (key == null)
      values = keys.Where(entry => entry.Value.CanSyncAll)
        .ToDictionary(entry => entry.Key, entry => entry.Value.Values.Single(), StringComparer.OrdinalIgnoreCase);
    else
    {
      if (!keys.TryGetValue(key, out var entry) || !entry.CanSyncRow(objects.Count(item => item.Text.Writable))) return;
      string? value = entry.Values.Count == 1 ? entry.Values.Single() : ChooseValue(doc, key, entry.Values);
      if (value == null || !ScopeUnchanged(doc, ids)) return;
      objects = ReadSelection(doc, ids);
      if (objects.Length != ids.Length || !objects.Any(item => item.Text.Values.TryGetValue(key, out var current)
        && string.Equals(value, current, StringComparison.Ordinal))) return;
      values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value };
    }
    if (values.Count == 0) return;
    Apply(doc, objects, values, missingOnly);
  }

  private static string? ChooseValue(RhinoDoc doc, string key, IEnumerable<string> options)
  {
    var values = options.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    static string Caption(string value)
    {
      if (value.Length == 0) return "(empty)";
      string line = value.Replace("\r", "").Replace("\n", " ").Replace("\t", " ");
      return line.Length <= 60 ? line : line[..57] + "...";
    }
    using var dialog = new Dialog<string?> { Title = $"Sync {key}", ClientSize = new Size(380, 168), Padding = new Padding(8) };
    var choice = new DropDown { DataStore = values.Select(Caption).ToArray(), SelectedIndex = -1 };
    var preview = new TextArea { ReadOnly = true, Wrap = true };
    var apply = new Button { Text = "Apply to all", Enabled = false };
    var cancel = new Button { Text = "Cancel" };
    choice.SelectedIndexChanged += (_, _) =>
    {
      apply.Enabled = choice.SelectedIndex >= 0;
      preview.Text = apply.Enabled ? values[choice.SelectedIndex] : "";
    };
    apply.Click += (_, _) => { if (choice.SelectedIndex >= 0) dialog.Close(values[choice.SelectedIndex]); };
    cancel.Click += (_, _) => dialog.Close(null);
    dialog.DefaultButton = apply;
    dialog.AbortButton = cancel;
    dialog.Content = new TableLayout { Spacing = new Size(4, 4), Rows =
      { new TableRow(choice), new TableRow(preview) { ScaleHeight = true },
        new TableRow(new StackLayout { Orientation = Orientation.Horizontal, Spacing = 4,
          HorizontalContentAlignment = HorizontalAlignment.Right, Items = { apply, cancel } }) } };
    return dialog.ShowModal(RhinoEtoApp.MainWindowForDocument(doc));
  }

  private void Apply(RhinoDoc doc, SelectionItem[] objects, Dictionary<string, string> values, bool missingOnly)
  {
    uint undo = 0;
    bool attempted = false, changed = false;
    try
    {
      foreach (var item in objects)
      {
        var todo = values.Where(value => NeedsWrite(item.Text, value.Key, value.Value, missingOnly)).ToArray();
        if (todo.Length == 0) continue;
        using var attributes = item.Object.Attributes.Duplicate();
        if (todo.Any(value => !attributes.SetUserString(value.Key, value.Value)
          || !string.Equals(attributes.GetUserString(value.Key), value.Value, StringComparison.Ordinal)))
        {
          Log.Write("AttributeSync", $"Could not set user text for object {item.Object.Id}.");
          continue;
        }
        if (!attempted)
        {
          undo = doc.BeginUndoRecord("Properties+ Sync Attribute User Text");
          attempted = true;
        }
        if (doc.Objects.ModifyAttributes(item.Object, attributes, true))
          changed = true;
        else
          Log.Write("AttributeSync", $"Could not commit user text for object {item.Object.Id}.");
      }
    }
    finally
    {
      if (undo != 0) doc.EndUndoRecord(undo);
      if (changed) _refresh();
    }
  }
}
