using System.Globalization;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace vObjectPropertiesPlus.Helpers;

internal sealed record PartDataTarget(string Key, string Name, Guid BoundaryId)
{
  internal Guid[] Members { get; init; } = [];
  internal string[] LegacyKeys { get; init; } = [];
}

internal static class PartDataTargets
{
  private const string ReferenceLayer = "Reference";
  private const string TableGroupIdKey = "vNest.tableGroupId"; // Identifies the actual owning table group, even in a larger selection.

  internal sealed record PlacedPart(string Table, double? Angle, double? X, double? Y, bool? Flipped);
  private sealed record PlacedTable(string Name, Plane Frame);

  internal static IReadOnlyDictionary<string, PlacedPart> ReadPlacements(RhinoDoc doc,
    IReadOnlyList<PartDataTarget> targets, PartMembershipIndex membership)
  {
    var result = new Dictionary<string, PlacedPart>(StringComparer.Ordinal);
    var tables = new Dictionary<int, PlacedTable?>();
    var readFrame = VToolsApi.Current?.ReadTableFrame;
    foreach (var target in targets)
    {
      if (doc.Objects.FindId(target.BoundaryId) is not {} boundary
        || string.IsNullOrEmpty(boundary.Attributes.GetUserString("vNest.part"))) continue;
      int parent = membership.ParentOf(target);
      var table = parent >= 0 ? ReadTable(parent)
        : (boundary.Attributes.GetGroupList() ?? []).Select(ReadTable).OfType<PlacedTable>().FirstOrDefault();
      if (table == null) continue;
      var bounds = table.Frame.IsValid && boundary.Geometry is Curve { IsClosed: true } outline
        ? outline.GetBoundingBox(table.Frame) : BoundingBox.Unset;
      string? rotation = boundary.Attributes.GetUserString("vNest.rotation");
      double? angle = double.TryParse(rotation, NumberStyles.Float, CultureInfo.InvariantCulture, out double degrees)
        && double.IsFinite(degrees) ? degrees : null;
      bool? flipped = bool.TryParse(boundary.Attributes.GetUserString("vNest.flipped"), out bool mirror) ? mirror : null;
      result[target.Key] = new(table.Name, angle, bounds.IsValid ? bounds.Min.X : null, bounds.IsValid ? bounds.Min.Y : null, flipped);
    }
    return result;

    PlacedTable? ReadTable(int index)
    {
      if (tables.TryGetValue(index, out var known)) return known;
      tables[index] = null;
      if (index < 0 || index >= doc.Groups.Count || doc.Groups[index] is not { IsDeleted: false } group) return null;
      bool IsBorder(RhinoObject obj) =>
        (obj.Attributes.GetUserString("vNest.role") == "table-border" || obj.Attributes.Name == "NestTable")
        && (!Guid.TryParse(obj.Attributes.GetUserString(TableGroupIdKey), out var owner) || owner == group.Id)
        && obj.Geometry is Curve;
      Guid borderId = membership.TableBorder(index);
      var border = borderId == Guid.Empty ? null : doc.Objects.FindId(borderId);
      if (border == null || border.IsDeleted || !IsBorder(border) || border.Attributes.GetGroupList()?.Contains(index) != true)
      {
        border = doc.Groups.GroupMembers(index)?.FirstOrDefault(IsBorder);
        if (border == null) return null;
        membership.RememberTableBorder(index, border.Id);
      }

      var frame = Plane.Unset;
      try
      {
        if (readFrame != null && readFrame(doc, border, out var placedFrame)) frame = placedFrame;
      }
      catch (Exception ex) { Log.Write("PartData", $"Cannot read table coordinates: {ex.GetBaseException().Message}"); }
      string? name = border.Attributes.GetUserString("vNest.tableName");
      return tables[index] = new(string.IsNullOrWhiteSpace(name) ? group.Name : name, frame);
    }
  }

  internal static bool IsCandidate(RhinoObject obj)
  {
    if (obj.IsDeleted || IsTableDecoration(obj)) return false;
    var groups = obj.Attributes.GetGroupList() ?? Array.Empty<int>();
    if (Supported(obj) && (groups.Length > 0 || obj.Geometry is Curve { IsClosed: true } || IsSeamAllowance(obj))) return true;
    if (HasType(obj)) return true;
    var doc = obj.Document;
    return doc != null && (HasRecord(doc, BoundaryKey(obj.Id)) || groups.Any(index =>
      index >= 0 && index < doc.Groups.Count && doc.Groups[index] is { IsDeleted: false } group && HasRecord(doc, GroupKey(group.Id))));
  }

  private static bool HasType(RhinoObject obj) =>
    !string.IsNullOrWhiteSpace(obj.Attributes.GetUserString(PartFieldCatalog.PartTypeAttribute));

  private static string BoundaryKey(Guid id) => "boundary-" + id.ToString("N");
  private static string GroupKey(Guid id) => "group-" + id.ToString("N");
  private static bool HasRecord(RhinoDoc doc, string key) =>
    !string.IsNullOrEmpty(doc.Strings.GetValue(PartDataStore.NestSection, key))
    || !string.IsNullOrEmpty(doc.Strings.GetValue(PartDataStore.NamesSection, key))
    || !string.IsNullOrEmpty(doc.Strings.GetValue(PartDataStore.CustomSection, key));

  private static bool IsSeamAllowance(RhinoObject obj) => obj.Geometry is Curve
    && (obj.Attributes.GetUserString("vSeam.role") is "envelope" or "edge" or "join" or "chamfer" or "cap"
      || string.Equals(obj.Attributes.Name, "SeamAllowance", StringComparison.OrdinalIgnoreCase));

  private static bool Supported(RhinoObject obj) => !obj.IsDeleted && !IsTableDecoration(obj)
    && obj.Geometry is Curve or AnnotationBase or Rhino.Geometry.Point or TextDot;

  private static bool IsTableDecoration(RhinoObject obj) =>
    obj.Attributes.GetUserString("vNest.role") is "table-border" or "table-label" or "table-label-frame"
      or "table-label-divider" or "table-material-frame" or "table-header-fill" or "table-solver-info"
    || obj.Attributes.Name == "NestTable";

  internal static async Task<IReadOnlyList<PartDataTarget>> ResolveAsync(RhinoDoc doc,
    IReadOnlyList<RhinoObject> selection, PartMembershipIndex index, Func<Task> checkpoint)
  {
    var groups = new Dictionary<int, RhinoObject[]>();
    RhinoObject[] Members(int index)
    {
      if (!groups.TryGetValue(index, out var result))
        groups[index] = result = doc.Groups.GroupMembers(index) ?? [];
      return result;
    }
    var sizes = new Dictionary<int, int>();
    int GroupSize(int group)
    {
      if (!sizes.TryGetValue(group, out int count))
        sizes[group] = count = group >= 0 && group < doc.Groups.Count && !doc.Groups[group].IsDeleted
          ? doc.Groups.GroupObjectCount(group) : 0;
      return count;
    }
    var fingerprints = new Dictionary<int, byte[]>();
    var geometry = await ResolveGeometry(doc, selection, Members, GroupSize, index, fingerprints, checkpoint);
    var confirmed = geometry.Select(target => target.Key).ToHashSet(StringComparer.Ordinal);
    var stored = await ResolveStored(doc, selection, Members, confirmed, checkpoint);
    var targets = PreferGeometryRecords(geometry, stored);
    var resolved = targets.ToDictionary(target => target.Key, StringComparer.Ordinal);
    var seen = new HashSet<Guid>();
    var shared = new HashSet<Guid>();
    foreach (var target in targets)
      foreach (var id in target.Members)
        if (!seen.Add(id)) shared.Add(id);
    var verified = new List<(int Group, PartDataTarget Target, int Parent)>();
    foreach (var (group, members) in groups)
    {
      await checkpoint();
      if (members.Length == 0 || doc.Groups[group] is not { IsDeleted: false } owner) continue;
      string key = GroupKey(owner.Id);
      if (!confirmed.Contains(key) || !resolved.TryGetValue(key, out var target) ||
        target.Members.Length != members.Length) continue;
      var ids = target.Members.ToHashSet();
      if (ids.Count != members.Length || !ids.Contains(target.BoundaryId) || ids.Overlaps(shared) ||
        members.Any(member => !ids.Remove(member.Id))) continue;
      if (PartMembershipIndex.TryGetParent(group, members.Length,
        members.Select(member => member.Attributes.GetGroupList()), GroupSize, out int parent))
        verified.Add((group, target, parent));
    }
    await checkpoint();
    foreach (var (group, target, parent) in verified)
    {
      index.Remember(group, target, parent);
      if (fingerprints.TryGetValue(group, out var fingerprint))
        PartIdentityCache.Current.Remember(fingerprint, target.BoundaryId);
    }
    return targets;
  }

  internal static IReadOnlyList<PartDataTarget> PreferGeometryRecords(IReadOnlyList<PartDataTarget> geometry, IReadOnlyList<PartDataTarget> stored)
  {
    var byKey = geometry.Select(target => target.Key).ToHashSet(StringComparer.Ordinal);
    ILookup<Guid, PartDataTarget>? byMember = null;
    var aliases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    var unresolved = new List<PartDataTarget>();
    foreach (var target in stored)
    {
      if (byKey.Contains(target.Key)) continue;
      byMember ??= geometry.SelectMany(part => part.Members.Append(part.BoundaryId).Distinct().Select(id => (Id: id, Target: part)))
        .ToLookup(entry => entry.Id, entry => entry.Target);
      var owners = byMember[target.BoundaryId].Take(2).ToArray();
      if (owners.Length != 1 || target.Members.Any(id => !owners[0].Members.Contains(id) && id != owners[0].BoundaryId))
      { unresolved.Add(target); continue; }
      string key = owners[0].Key;
      if (!aliases.TryGetValue(key, out var keys)) aliases[key] = keys = [];
      keys.Add(target.Key);
    }
    return geometry.Select(target => target with
      { LegacyKeys = new[] { BoundaryKey(target.BoundaryId) }.Concat(aliases.GetValueOrDefault(target.Key) ?? [])
        .Where(key => key != target.Key).Distinct(StringComparer.Ordinal).ToArray() })
      .Concat(unresolved).DistinctBy(target => target.Key).ToArray();
  }

  private sealed record StoredGroup(string Key, string Name, RhinoObject[] Members);

  private static async Task<List<PartDataTarget>> ResolveStored(RhinoDoc doc, IReadOnlyList<RhinoObject> selection,
    Func<int, RhinoObject[]> membersOf, HashSet<string> confirmed, Func<Task> checkpoint)
  {
    var result = new Dictionary<string, PartDataTarget>(StringComparer.Ordinal);
    var groupRecords = new Dictionary<int, StoredGroup?>();
    foreach (var obj in selection.Where(obj => !obj.IsDeleted && !IsTableDecoration(obj)))
    {
      await checkpoint();
      StoredGroup? smallest = null;
      foreach (int index in obj.Attributes.GetGroupList() ?? Array.Empty<int>())
      {
        if (!groupRecords.TryGetValue(index, out var record))
        {
          record = null;
          if (index >= 0 && index < doc.Groups.Count && doc.Groups[index] is { IsDeleted: false } group)
          {
            string key = GroupKey(group.Id);
            if (HasRecord(doc, key))
            {
              var members = membersOf(index).Where(member => !member.IsDeleted).ToArray();
              if (members.Length > 0 && !members.Any(IsTableDecoration))
                record = new StoredGroup(key, group.Name, members);
            }
          }
          groupRecords[index] = record;
        }
        if (record != null && (smallest == null || record.Members.Length < smallest.Members.Length))
          smallest = record;
      }
      if (smallest != null)
      {
        if (confirmed.Contains(smallest.Key) || result.ContainsKey(smallest.Key)) continue;
        var boundary = smallest.Members.OrderByDescending(HasType).ThenByDescending(IsSeamAllowance)
          .ThenByDescending(member => member.Geometry is Curve { IsClosed: true }).First();
        Add(smallest.Key, boundary, smallest.Name, smallest.Members.Select(member => member.Id).ToArray());
      }
      else
      {
        string key = BoundaryKey(obj.Id);
        if (HasRecord(doc, key) || HasType(obj)) Add(key, obj, obj.Attributes.Name);
      }
    }
    return result.Values.ToList();

    void Add(string key, RhinoObject boundary, string name, Guid[]? members = null)
    {
      if (string.IsNullOrWhiteSpace(name)) name = "Part " + boundary.Id.ToString("N")[..8];
      result.TryAdd(key, new PartDataTarget(key, name, boundary.Id) { Members = members ?? [boundary.Id] });
    }
  }

  private static async Task<IReadOnlyList<PartDataTarget>> ResolveGeometry(RhinoDoc doc,
    IReadOnlyList<RhinoObject> selection, Func<int, RhinoObject[]> membersOf, Func<int, int> groupSize,
    PartMembershipIndex index, Dictionary<int, byte[]> fingerprints, Func<Task> checkpoint)
  {
    var originalIds = new HashSet<Guid>();
    var objects = new Dictionary<Guid, RhinoObject>(selection.Count);
    var groups = new List<int[]>(selection.Count);
    foreach (var obj in selection)
    {
      await checkpoint();
      if (!Supported(obj) || !objects.TryAdd(obj.Id, obj)) continue;
      originalIds.Add(obj.Id);
      groups.Add((obj.Attributes.GetGroupList() ?? [])
        .Where(index => index >= 0 && index < doc.Groups.Count && !doc.Groups[index].IsDeleted)
        .OrderBy(groupSize).ToArray());
    }

    // vNest identifies the smallest complete part group, not an enclosing assembly.
    int levels = Math.Max(1, groups.Select(list => list.Length).DefaultIfEmpty().Max());
    var api = VToolsApi.Current;
    if (api?.Parts == null && api?.PartSteps == null) return [];
    var expanded = new HashSet<int>();
    for (int level = 0; level < levels; level++)
    {
      foreach (var list in groups)
      {
        if (list.Length <= level || !expanded.Add(list[level])) continue;
        foreach (var member in membersOf(list[level]))
        {
          await checkpoint();
          if (!objects.ContainsKey(member.Id) && Supported(member))
            objects.Add(member.Id, member);
        }
      }
      if (level == 0 && await TryReuseGroups(doc, objects, originalIds, expanded, membersOf, groupSize,
        index, fingerprints, api, checkpoint) is { } reused) return reused;
      if (level != 0) fingerprints.Clear();
      var targets = await CaptureShared(doc, objects, originalIds, api, checkpoint);
      if (targets.Count > 0)
        return targets;
    }
    return [];
  }

  // A loose detail can belong to another selected region. Only split the read
  // when both the reused and newly discovered groups account for every member.
  private static async Task<List<PartDataTarget>?> TryReuseGroups(RhinoDoc doc,
    Dictionary<Guid, RhinoObject> objects, HashSet<Guid> originalIds, HashSet<int> expanded,
    Func<int, RhinoObject[]> membersOf, Func<int, int> size, PartMembershipIndex index,
    Dictionary<int, byte[]> fingerprints, VToolsApi api, Func<Task> checkpoint)
  {
    if (expanded.Count == 0) return null;
    var order = new List<string>(expanded.Count);
    var found = new Dictionary<string, PartDataTarget>(StringComparer.Ordinal);
    var pending = new Dictionary<string, Guid[]>(StringComparer.Ordinal);
    var candidates = new Dictionary<int, byte[]>();
    var covered = new HashSet<Guid>();
    int restored = 0;
    foreach (int group in expanded)
    {
      await checkpoint();
      var members = membersOf(group);
      if (!PartMembershipIndex.TryGetParent(group, members.Length,
        members.Select(obj => obj.Attributes.GetGroupList()), size, out int parent)) return null;
      Guid groupId = doc.Groups[group].Id;
      string key = GroupKey(groupId);
      var ids = members.Select(member => member.Id).ToArray();
      if (ids.Any(id => !objects.ContainsKey(id) || !covered.Add(id))) return null;
      order.Add(key);
      if (index.GroupTarget(group) is { } known && known.Key == key &&
        known.Members.Length == ids.Length && known.Members.ToHashSet().SetEquals(ids))
      {
        found.Add(key, known);
        continue;
      }

      if (api.PartReaderStamp.Value is { } stamp && PartIdentityCache.Fingerprint(doc, stamp, groupId,
        parent < 0 ? Guid.Empty : doc.Groups[parent].Id, members) is { } fingerprint)
      {
        candidates[group] = fingerprint;
        Guid boundary = PartIdentityCache.Current.Find(fingerprint, ids);
        if (boundary != Guid.Empty && objects[boundary].Geometry is Curve)
        {
          found.Add(key, GeometryTarget(doc, objects, key, objects[boundary], ids));
          restored++;
          continue;
        }
      }
      pending.Add(key, ids);
    }
    if (covered.Count != objects.Count) return null;
    foreach (var pair in candidates) fingerprints.Add(pair.Key, pair.Value);
    if (found.Count == 0) return null;
    if (pending.Count != 0)
    {
      var missing = pending.Values.SelectMany(ids => ids).ToHashSet();
      var subset = objects.Where(pair => missing.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
      var fresh = await CaptureShared(doc, subset, originalIds, api, checkpoint);
      if (fresh.Count != pending.Count) return null;
      foreach (var part in fresh)
      {
        if (!pending.TryGetValue(part.Key, out var ids) || !ids.Contains(part.BoundaryId) ||
          ids.Length != part.Members.Length || !ids.ToHashSet().SetEquals(part.Members) ||
          !found.TryAdd(part.Key, part)) return null;
      }
    }
    Log.Write("PartData", $"groups={found.Count}, restored={restored}, memory={found.Count - restored - pending.Count}, scanned={pending.Count}");
    return order.Select(key => found[key]).ToList();
  }

  private static PartDataTarget GeometryTarget(RhinoDoc doc, Dictionary<Guid, RhinoObject> objects,
    string key, RhinoObject boundary, Guid[] members)
  {
    Guid boundaryId = boundary.Id;
    var label = members.Select(id => objects.GetValueOrDefault(id)).OfType<RhinoObject>()
      .Where(obj => obj.Geometry is TextEntity text && !string.IsNullOrWhiteSpace(text.PlainText))
      .OrderByDescending(obj => LeafLayer(doc, obj) == ReferenceLayer)
      .ThenByDescending(obj => ((TextEntity)obj.Geometry).TextHeight).FirstOrDefault();
    string name = label?.Geometry is TextEntity tag ? System.Text.RegularExpressions.Regex.Replace(tag.PlainText, @"\s+", " ").Trim()
      : (boundary.Attributes.GetGroupList() ?? []).Where(index => doc.Groups[index] is { IsDeleted: false } group && GroupKey(group.Id) == key)
        .Select(index => doc.Groups[index].Name).FirstOrDefault() ?? boundary.Attributes.Name;
    if (string.IsNullOrWhiteSpace(name)) name = "Part " + boundaryId.ToString("N")[..8];
    return new(key, name, boundaryId) { Members = members };
  }

  private static async Task<List<PartDataTarget>> CaptureShared(RhinoDoc doc, Dictionary<Guid, RhinoObject> objects,
    HashSet<Guid> originalIds, VToolsApi api, Func<Task> checkpoint)
  {
    try
    {
      var ids = objects.Keys.ToArray();
      var parts = new List<(string Key, Guid Boundary, Guid[] Members)>();
      if (api.PartSteps != null)
      {
        foreach (var step in api.PartSteps(doc, ids))
        {
          if (step.HasValue) parts.Add(step.Value);
          await checkpoint();
        }
      }
      else if (api.Parts != null) parts.AddRange(api.Parts(doc, ids));
      else return [];
      var targets = new List<PartDataTarget>();
      foreach (var (key, boundaryId, members) in parts)
      {
        await checkpoint();
        if (!members.Any(originalIds.Contains) || !objects.TryGetValue(boundaryId, out var boundary)) continue;
        targets.Add(GeometryTarget(doc, objects, key, boundary, members));
      }
      return targets;
    }
    catch (OperationCanceledException) { throw; }
    catch (Exception ex) { Log.Write("PartData", $"Shared vNest part discovery unavailable: {ex.GetBaseException().Message}"); return []; }
  }

  private static string LeafLayer(RhinoDoc doc, RhinoObject obj) => obj.Attributes.LayerIndex >= 0
    && obj.Attributes.LayerIndex < doc.Layers.Count ? doc.Layers[obj.Attributes.LayerIndex].FullPath.Split("::").Last() : "";
}
