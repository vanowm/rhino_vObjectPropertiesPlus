using Rhino;
using Rhino.DocObjects;

namespace vObjectPropertiesPlus.Helpers;

// Runtime serials change on object replacement even when the document keeps the same object IDs.
// Keep this key separate so a cached part list never retains old RhinoObject wrappers.
internal sealed class SelectionKey(uint document, double tolerance, uint[] serials)
{
  internal uint Document { get; } = document;
  private double Tolerance { get; } = tolerance;
  private uint[] Serials { get; } = serials;

  internal bool Matches(SelectionKey? other) => ReferenceEquals(this, other)
    || (other != null && Document == other.Document && Tolerance == other.Tolerance
        && Serials.AsSpan().SequenceEqual(other.Serials));
}

internal sealed class SelectionSnapshot
{
  internal static readonly SelectionSnapshot Empty = new(null, []);
  internal RhinoObject[] Objects { get; }
  internal Guid[] OrderedIds { get; }
  internal HashSet<Guid> Ids { get; }
  internal SelectionKey Key { get; }
  private HashSet<int>? _groups;
  internal HashSet<int> Groups => _groups ??= Objects.SelectMany(obj => obj.Attributes.GetGroupList() ?? []).ToHashSet();
  internal bool HasBlocks { get; }

  internal SelectionSnapshot(RhinoDoc? doc, IReadOnlyList<RhinoObject> objects)
  {
    Objects = new RhinoObject[objects.Count];
    OrderedIds = new Guid[objects.Count];
    Ids = new HashSet<Guid>(objects.Count);
    var serials = new uint[objects.Count];
    for (int i = 0; i < objects.Count; i++)
    {
      var obj = objects[i];
      Objects[i] = obj;
      OrderedIds[i] = obj.Id;
      Ids.Add(OrderedIds[i]);
      serials[i] = obj.RuntimeSerialNumber;
      HasBlocks |= obj is InstanceObject;
    }
    Key = new SelectionKey(doc?.RuntimeSerialNumber ?? 0, doc?.ModelAbsoluteTolerance ?? 0, serials);
  }

  internal static List<RhinoObject> Query(RhinoDoc doc) => doc.Objects.GetObjectList(new ObjectEnumeratorSettings
  {
    SelectedObjectsFilter = true,
    SubObjectSelected = true,
    ReferenceObjects = true
  }).ToList();
}
