using System.Security.Cryptography;
using Rhino;
using Rhino.DocObjects;

namespace vObjectPropertiesPlus.Helpers;

// Only proofs of a complete group and its vNest boundary survive a Rhino restart.
// No document paths, geometry, field values or object IDs are saved in settings.
internal sealed class PartIdentityCache
{
  private const string Setting = "PartIdentityProofsV1";
  private const int Capacity = 2048;
  private static PartIdentityCache? _current;
  private readonly Queue<string> _order = [];
  private readonly HashSet<string> _proofs = [];
  private bool _dirty;

  internal static PartIdentityCache Current => _current ??= Load();

  private static PartIdentityCache Load()
  {
    var cache = new PartIdentityCache();
    try
    {
      string saved = vObjectPropertiesPlusPlugIn.Instance.Settings.GetString(Setting, "");
      foreach (string proof in saved.Split(';', StringSplitOptions.RemoveEmptyEntries).TakeLast(Capacity))
        if (proof.Length == 44 && cache._proofs.Add(proof)) cache._order.Enqueue(proof);
    }
    catch (Exception ex) { Log.Write("PartData", $"Cannot load saved part identities: {ex.Message}"); }
    return cache;
  }

  internal static void SaveOnClose()
  {
    if (_current is not { _dirty: true } cache) return;
    try
    {
      var plugin = vObjectPropertiesPlusPlugIn.Instance;
      plugin.Settings.SetString(Setting, string.Join(";", cache._order));
      plugin.SaveSettings();
      cache._dirty = false;
    }
    catch (Exception ex) { Log.Write("PartData", $"Cannot save part identities: {ex.Message}"); }
  }

  internal static byte[]? Fingerprint(RhinoDoc doc, string reader, Guid group, Guid parent, RhinoObject[] members)
  {
    try
    {
      using var bytes = new MemoryStream();
      using var writer = new BinaryWriter(bytes);
      writer.Write(reader);
      writer.Write(doc.ModelAbsoluteTolerance);
      writer.Write((int)doc.ModelUnitSystem);
      writer.Write(group.ToByteArray());
      writer.Write(parent.ToByteArray());
      foreach (var obj in members)
      {
        var attributes = obj.Attributes;
        writer.Write(obj.Id.ToByteArray());
        writer.Write((int)obj.ObjectType);
        writer.Write(obj.Geometry.DataCRC(0));
        writer.Write(attributes.Name ?? "");
        writer.Write(doc.Layers[attributes.LayerIndex].FullPath);
        if (attributes.UserStringCount == 0) { writer.Write(0); continue; }
        var strings = attributes.GetUserStrings();
        writer.Write(strings.Count);
        foreach (string? key in strings)
        {
          writer.Write(key ?? "");
          writer.Write(strings[key] ?? "");
        }
      }
      return SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
    }
    catch (Exception ex)
    {
      Log.Write("PartData", $"Cannot validate saved group; using vNest: {ex.Message}");
      return null;
    }
  }

  private static string Proof(byte[] fingerprint, Guid boundary)
  {
    Span<byte> input = stackalloc byte[48];
    fingerprint.CopyTo(input);
    boundary.TryWriteBytes(input[32..]);
    return Convert.ToBase64String(SHA256.HashData(input));
  }

  internal Guid Find(byte[] fingerprint, IEnumerable<Guid> candidates)
  {
    if (_proofs.Count == 0) return Guid.Empty;
    Guid found = Guid.Empty;
    foreach (var id in candidates)
    {
      if (!_proofs.Contains(Proof(fingerprint, id))) continue;
      if (found != Guid.Empty) return Guid.Empty;
      found = id;
    }
    return found;
  }

  internal void Remember(byte[] fingerprint, Guid boundary)
  {
    string proof = Proof(fingerprint, boundary);
    if (!_proofs.Add(proof)) return;
    if (_order.Count == Capacity) _proofs.Remove(_order.Dequeue());
    _order.Enqueue(proof);
    _dirty = true;
  }
}
