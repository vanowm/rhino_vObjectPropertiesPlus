using System.Diagnostics;
using System.Reflection;
using Rhino;
using Rhino.DocObjects;
using Rhino.UI.ObjectProperties;
using vObjectPropertiesPlus.Helpers;

namespace vObjectPropertiesPlus.Views;

// Retain only the last native grid. Detach its edit targets while hidden; a
// matching selection can reuse the rows only if the panel still has them.
internal sealed class AttributeGridBinding(UserStringsPanelControl panel, AttributeUserTextSync sync)
{
  private static readonly FieldInfo? AttributeRowsField = typeof(UserStringsPanelControl)
    .GetField("m_collection", BindingFlags.Instance | BindingFlags.NonPublic);
  private SelectionKey? _key;
  private HashSet<Guid>? _ids;
  private (string Key, string Value)[]? _rows;
  private bool Ready { get; set; }
  internal SectionWork Work { get; } = new("Attribute User Text");

  private ICollection<UserStringItem>? Rows => AttributeRowsField?.GetValue(panel) as ICollection<UserStringItem>;

  internal void Invalidate()
  {
    _key = null;
    _ids = null;
    _rows = null;
    Ready = false;
  }

  internal void AttributesChanged(RhinoModifyObjectAttributesEventArgs e)
  {
    if (e.Document.RuntimeSerialNumber == _key?.Document && e.RhinoObject is { } obj &&
      _ids?.Contains(obj.Id) == true && AttributeUserTextChanged(e.OldAttributes, e.NewAttributes))
      Invalidate();
  }

  private static bool AttributeUserTextChanged(ObjectAttributes? before, ObjectAttributes? after)
  {
    if (before == null || after == null || before.Mode != after.Mode || before.LayerIndex != after.LayerIndex ||
      before.UserStringCount != after.UserStringCount)
      return true;
    if (before.UserStringCount == 0)
      return false;
    var oldText = before.GetUserStrings();
    var newText = after.GetUserStrings();
    return !oldText.AllKeys.SequenceEqual(newText.AllKeys, StringComparer.Ordinal) ||
      oldText.AllKeys.Any(key => !string.Equals(oldText[key], newText[key], StringComparison.Ordinal));
  }

  internal bool IsBound(SelectionSnapshot scope) => Ready && CanReuse(scope);

  internal void Detach()
  {
    Work.Cancel();
    Ready = false;
    panel.SelectedObjects = [];
    sync.Clear();
  }

  internal Task PrepareAsync(RhinoDoc doc, SelectionSnapshot scope, Func<Task> checkpoint) =>
    sync.UpdateAsync(doc, scope, checkpoint);

  private bool CanReuse(SelectionSnapshot scope)
  {
    if (scope.HasBlocks || !scope.Key.Matches(_key) || _rows == null || Rows is not { } rows ||
      rows.Count != _rows.Length) return false;
    int i = 0;
    foreach (var row in rows)
      if (row.IsFunction || row.IsBlockAttribute || _rows[i++] != (row.Key, row.Value)) return false;
    return true;
  }

  internal int Bind(RhinoDoc doc, SelectionSnapshot scope)
  {
    long start = Stopwatch.GetTimestamp();
    panel.Document = doc;
    panel.SelectedObjects = scope.Objects;
    bool reuse = CanReuse(scope);
    if (!reuse)
    {
      Invalidate();
      var grid = panel.Grid;
      grid?.SuspendLayout();
      try { panel.InitializeControls(scope.Objects); }
      finally { grid?.ResumeLayout(); }
      _key = scope.Key;
      _ids = scope.Ids;
      if (!scope.HasBlocks && Rows is { } rows && !rows.Any(row => row.IsFunction || row.IsBlockAttribute))
        _rows = rows.Select(row => (row.Key, row.Value)).ToArray();
    }
    Ready = true;
    int count = Rows?.Count ?? AttributeKeyCount(scope.Objects);
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (ms >= 20 || reuse)
      Log.Write("SelectionTiming", $"Attribute grid: objects={scope.Objects.Length}, keys={count}, reused={reuse}, native={ms:0.0}ms");
    return count;
  }

  private static int AttributeKeyCount(IReadOnlyList<RhinoObject> objects) => objects
    .Select(obj => obj.Attributes).Where(attributes => attributes.UserStringCount > 0)
    .SelectMany(attributes => attributes.GetUserStrings().AllKeys)
    .Where(key => !string.IsNullOrEmpty(key)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
}
