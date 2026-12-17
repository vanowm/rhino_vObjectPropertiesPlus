namespace vObjectPropertiesPlus.Helpers;

// Only index complete groups whose membership agrees with vNest. A partial or
// overlapping group must be resolved in context rather than guessed from an ID.
internal sealed class PartMembershipIndex
{
  private sealed record Entry(int Group, PartDataTarget Target, int Parent);
  private readonly Dictionary<Guid, Entry> _members = [];
  private readonly Dictionary<int, Entry> _groups = [];
  private readonly Dictionary<int, HashSet<int>> _children = [];
  private readonly Dictionary<int, Guid> _tableBorders = [];
  // Keep mixed selections as a whole: loose details may be assigned by proximity.
  private const int RecentLimit = 4;
  private readonly Queue<(SelectionKey Key, IReadOnlyList<PartDataTarget> Targets)> _recent = [];
  private uint _document;
  private double _tolerance;
  internal int GroupCount => _groups.Count;

  internal void Clear()
  {
    _members.Clear();
    _groups.Clear();
    _children.Clear();
    _tableBorders.Clear();
    _recent.Clear();
  }

  internal void Begin(uint document, double tolerance)
  {
    if (_document == document && _tolerance == tolerance) return;
    Clear();
    _document = document;
    _tolerance = tolerance;
  }

  // A placed part may also belong to its enclosing table. Every member must
  // agree on the same strictly larger parent, regardless of group list order.
  internal static bool TryGetParent(int group, int count, IEnumerable<int[]?> memberships,
    Func<int, int> size, out int parent)
  {
    parent = -1;
    int seen = 0;
    foreach (var groups in memberships)
    {
      if (groups == null || groups.Length is < 1 or > 2 || !groups.Contains(group)) return false;
      int other = groups.Length == 1 ? -1 : groups[0] == group ? groups[1] : groups[0];
      if (seen++ != 0 && other != parent) return false;
      parent = other;
    }
    return seen > 0 && seen == count && (parent == -1 || size(parent) > count);
  }

  internal int ParentOf(PartDataTarget target) =>
    _members.TryGetValue(target.BoundaryId, out var entry) && entry.Target.Key == target.Key ? entry.Parent : -1;

  internal Guid TableBorder(int group) => _tableBorders.GetValueOrDefault(group);

  internal void RememberTableBorder(int group, Guid id) => _tableBorders[group] = id;

  internal void Invalidate(int group)
  {
    _recent.Clear();
    _tableBorders.Remove(group);
    ForgetGroup(group);
    if (_children.Remove(group, out var children))
      foreach (int child in children) ForgetGroup(child);
  }

  private void ForgetGroup(int group)
  {
    if (!_groups.Remove(group, out var entry)) return;
    foreach (var id in entry.Target.Members) _members.Remove(id);
    if (_children.TryGetValue(entry.Parent, out var siblings))
    {
      siblings.Remove(group);
      if (siblings.Count == 0) _children.Remove(entry.Parent);
    }
  }

  internal void Invalidate(Guid id, IEnumerable<int> groups, int[]? previousGroups = null)
  {
    _recent.Clear();
    if (_members.TryGetValue(id, out var previous)) ForgetGroup(previous.Group);
    foreach (int group in groups)
    {
      if (TableBorder(group) == id) _tableBorders.Remove(group);
      ForgetGroup(group);
    }
    // A shrinking parent can stop being strictly larger than its child.
    if (previousGroups != null)
      foreach (int old in previousGroups)
        if (!groups.Contains(old)) Invalidate(old);
  }

  internal void RecordChanged(string key)
  {
    _recent.Clear();
    // Group names and field values are read on binding. A legacy boundary
    // record can also change which aliases map to a group.
    const string prefix = "boundary-";
    if (key.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParse(key.AsSpan(prefix.Length), out var id)
      && _members.TryGetValue(id, out var entry)) ForgetGroup(entry.Group);
  }

  internal void RememberSelection(SelectionKey key, IReadOnlyList<PartDataTarget> targets)
  {
    if (targets.Count == 0) return;
    if (_recent.Count == RecentLimit) _recent.Dequeue();
    _recent.Enqueue((key, targets));
  }

  internal PartDataTarget? GroupTarget(int group) => _groups.GetValueOrDefault(group)?.Target;

  internal bool TryResolve(SelectionKey key, IReadOnlyList<Guid> selection, out IReadOnlyList<PartDataTarget> targets)
  {
    foreach (var cached in _recent)
    {
      if (!key.Matches(cached.Key)) continue;
      targets = cached.Targets;
      return true;
    }
    targets = [];
    if (selection.Count == 0 || _members.Count == 0) return false;
    var found = new Dictionary<int, PartDataTarget>();
    foreach (var id in selection)
    {
      if (!_members.TryGetValue(id, out var entry)) return false;
      found.TryAdd(entry.Group, entry.Target);
    }
    targets = found.Values.ToArray();
    return true;
  }

  internal void Remember(int group, PartDataTarget target, int parent = -1)
  {
    ForgetGroup(group);
    var entry = new Entry(group, target, parent);
    foreach (var id in target.Members)
    {
      if (_members.TryGetValue(id, out var old)) ForgetGroup(old.Group);
      _members[id] = entry;
    }
    _groups.Add(group, entry);
    if (parent < 0) return;
    if (!_children.TryGetValue(parent, out var children)) _children[parent] = children = [];
    children.Add(group);
  }
}
