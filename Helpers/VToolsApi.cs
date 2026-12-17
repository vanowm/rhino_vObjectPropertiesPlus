using System.Globalization;
using System.Reflection;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace vObjectPropertiesPlus.Helpers;

// Optional, version-tolerant boundary. Rhino may load vTools after a panel has already opened.
internal sealed class VToolsApi
{
  private static volatile Assembly? _assembly;
  private static VToolsApi? _current;

  static VToolsApi()
  {
    AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
    {
      if (_assembly == null && e.LoadedAssembly.GetName().Name == "vTools")
        _assembly = e.LoadedAssembly;
    };
    _assembly ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "vTools");
  }

  internal static VToolsApi? Current => _assembly is { } assembly ? _current ??= new VToolsApi(assembly) : null;

  internal delegate bool TableFrame(RhinoDoc doc, RhinoObject border, out Plane frame);
  internal readonly string? Directory;
  internal readonly Lazy<string?> PartReaderStamp;
  internal readonly Func<RhinoDoc, Guid[], (string Key, Guid Boundary, Guid[] Members)[]>? Parts;
  internal readonly Func<RhinoDoc, Guid[], IEnumerable<(string Key, Guid Boundary, Guid[] Members)?>>? PartSteps;
  internal readonly Func<string>? FieldCatalog, MaterialRecipes, TableDisplay;
  internal readonly Func<Task<Dictionary<string, int>>>? Swatches;
  internal readonly Func<Action, Eto.Forms.Button>? ManagerButton;
  internal readonly Func<System.Drawing.Color>? LinkedColor;
  internal readonly TableFrame? ReadTableFrame;
  internal readonly Func<RhinoDoc, Guid[], bool>? EditTables;
  internal readonly Action<RhinoDoc, Guid, string>? RenameTable;
  internal readonly Action<RhinoDoc, Guid[], Eto.Forms.Window>? EditPlotOptions;
  internal readonly Func<double, CultureInfo, string?>? FormatYards;
  internal readonly Func<bool?[]>? Rulers;
  internal readonly Action<bool, bool, bool, bool, bool, bool?, bool, bool>? SetRulers;
  internal readonly Action<string, bool?>? SetTableDisplay;
  internal readonly Func<bool>? CursorLines;
  internal readonly Action<bool>? SetCursorLines;
  internal readonly EventInfo? YardageChanged, DisplayChanged, CursorChanged;
  internal readonly Func<RhinoDoc, Guid[], string>? Seam;
  internal readonly Func<RhinoDoc, Guid[], IEnumerable<string?>>? SeamSteps;
  internal readonly Func<RhinoDoc, Guid[], string, string, string>? EditSeam;
  internal readonly Func<RhinoDoc, string, string?>? PickLayer;

  private VToolsApi(Assembly assembly)
  {
    Directory = Path.GetDirectoryName(assembly.Location);
    PartReaderStamp = new(() => ReaderStamp(assembly));
    var nest = assembly.GetType("vTools.Commands.vNest");
    var seam = assembly.GetType("vTools.Commands.vSeam");
    var material = assembly.GetType("vTools.MaterialAppearance");
    Bind(nest, "GetPartSettingsTargets", out Parts);
    Bind(nest, "GetPartSettingsTargetSteps", out PartSteps);
    Bind(nest, "GetPartFieldCatalog", out FieldCatalog);
    Bind(nest, "GetPartMaterialRecipes", out MaterialRecipes);
    Bind(nest, "GetPartMaterialSwatchesAsync", out Swatches);
    Bind(nest, "TryGetPlacedTableFrame", out ReadTableFrame);
    Bind(nest, "EditPlacedTables", out EditTables);
    Bind(nest, "RenamePlacedTable", out RenameTable);
    Bind(nest, "EditPlacedTablePlotOptions", out EditPlotOptions);
    Bind(nest, "FormatTableYards", out FormatYards);
    Bind(nest, "GetSelectedTableRulerOptions", out Rulers);
    Bind(nest, "SetSelectedTableRulerOptions", out SetRulers);
    Bind(nest, "GetSelectedTableDisplayOptions", out TableDisplay);
    Bind(nest, "SetSelectedTableDisplayOption", out SetTableDisplay);
    Bind(nest, "GetTableCursorOrthoLines", out CursorLines);
    Bind(nest, "SetTableCursorOrthoLines", out SetCursorLines);
    YardageChanged = nest?.GetEvent("TableYardageDisplayChanged");
    DisplayChanged = nest?.GetEvent("TableDisplayOptionsChanged");
    CursorChanged = nest?.GetEvent("TableCursorOrthoLinesChanged");
    Bind(material, "ManagerButton", out ManagerButton);
    Bind(material, "get_PatternSmithColor", out LinkedColor);
    Bind(seam, "GetSeamSelection", out Seam);
    Bind(seam, "GetSeamSelectionSteps", out SeamSteps);
    Bind(seam, "ApplySeamSelection", out EditSeam);
    Bind(seam, "PickSeamOutputLayer", out PickLayer);
  }

  // Older vTools releases may not expose the same recognition settings.
  // Without a complete stamp, keep reuse within the current document only.
  private static string? ReaderStamp(Assembly assembly)
  {
    try
    {
      const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
      var planar = assembly.GetType("vTools.PlanarPartSelection");
      if (planar?.GetField("ConfiguredBoundarySamples", flags)?.GetValue(null) is not int samples ||
        planar.GetField("ConfiguredBoundaryToleranceFactor", flags)?.GetValue(null) is not double factor ||
        assembly.GetType("vTools.Commands.NestWorkflow")?.GetField("ConfiguredCutLayerPrefix", flags)?.GetValue(null) is not string prefix)
        return null;
      return FormattableString.Invariant($"{assembly.ManifestModule.ModuleVersionId}:{typeof(RhinoDoc).Module.ModuleVersionId}:{samples}:{factor:R}:{prefix}");
    }
    catch (Exception ex)
    {
      Log.Write("PartData", $"Saved part identities unavailable: {ex.Message}");
      return null;
    }
  }

  private static void Bind<T>(Type? type, string name, out T? call) where T : Delegate
  {
    call = null;
    if (type == null) return;
    try
    {
      var parameters = typeof(T).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType).ToArray();
      call = type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
        null, parameters, null)?.CreateDelegate<T>();
    }
    catch (Exception ex) { Log.Write("vTools", $"{name} unavailable: {ex.Message}"); }
  }
}
