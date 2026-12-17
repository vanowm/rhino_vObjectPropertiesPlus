using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace vObjectPropertiesPlus.Helpers;

internal static class CurveGeometry
{
  internal sealed class CurveInfo
  {
    private double? _length;
    internal double Length => _length ??= Curve.GetLength();
    public required Curve Curve { get; init; }
    public required RhinoObject ParentObject { get; init; }
    public bool IsSegment { get; init; }
    public bool IsEdge { get; init; }
    public int SegmentIndex { get; init; }
  }

  internal static (double Length, List<double> Radii, int Circles, int Arcs,
    List<(double a, double b)> Ellipses, List<(int sides, double circumRadius)> Polygons,
    List<(double width, double height)> Rectangles) Measure(IReadOnlyList<CurveInfo> curves, RhinoDoc? doc)
  {
    double totalCurveLength = 0.0;

    var circularRadii = new List<double>();
    int circleCount = 0;
    int arcCount = 0;
    var ellipseAxes = new List<(double a, double b)>();
    var polygonInfoData = new List<(int sides, double circumRadius)>();
    var rectangleSizes = new List<(double width, double height)>();
    double rectangleDistanceTolerance = Math.Max((doc?.ModelAbsoluteTolerance ?? RhinoMath.SqrtEpsilon) * 2.0, 1e-8);
    double rectangleAngleToleranceRadians = RhinoMath.ToRadians(2.0);
    Vector3d horizontalReference = GetHorizontalReference(doc);

    foreach (var curveInfo in curves)
    {
      Curve curve = curveInfo.Curve;

      totalCurveLength += curveInfo.Length;

      if (curve.TryGetCircle(out Circle circle))
      {
        circularRadii.Add(circle.Radius);
        circleCount++;
      }
      else if (curve.TryGetArc(out Arc arc))
      {
        circularRadii.Add(arc.Radius);
        arcCount++;
      }
      else if (curve.TryGetEllipse(out Ellipse ellipse))
      {
        double a = Math.Max(ellipse.Radius1, ellipse.Radius2);
        double b = Math.Min(ellipse.Radius1, ellipse.Radius2);
        ellipseAxes.Add((a, b));
      }

      if (TryGetRectangleDimensions(curve, rectangleDistanceTolerance, rectangleAngleToleranceRadians, horizontalReference, out double rectWidth, out double rectHeight))
        rectangleSizes.Add((rectWidth, rectHeight));
      else if (curve.TryGetPolyline(out Polyline polyPl) && polyPl.IsValid
        && TryGetRegularPolygon(polyPl, rectangleDistanceTolerance,
          out int polySides, out _, out _, out _, out double polyCircumR, out _))
      {
        polygonInfoData.Add((polySides, polyCircumR));
      }
    }
    return (totalCurveLength, circularRadii, circleCount, arcCount, ellipseAxes, polygonInfoData, rectangleSizes);
  }

  internal static string CurveTypeName(Curve c)
  {
    // Circle (check before arc — circles satisfy TryGetArc too).
    if (c.TryGetCircle(out _))
      return "circle";

    // Arc.
    if (c.TryGetArc(out _))
      return "arc";

    // Full ellipse.
    if (c.IsClosed && c.TryGetEllipse(out _))
      return "ellipse";

    // Polyline / line / rectangle / square.
    if (c.TryGetPolyline(out Polyline pl) && pl.IsValid)
    {
      if (pl.SegmentCount == 1)
        return "line";

      if (pl.IsClosed && pl.SegmentCount == 4 && IsPolylineRectangle(pl))
        return IsPolylineSquare(pl) ? "square" : "rectangle";

      if (pl.IsClosed && pl.SegmentCount >= 3
        && TryGetRegularPolygon(pl, RhinoMath.SqrtEpsilon * 100,
          out _, out _, out _, out _, out _, out _))
        return "polygon";

      return "polyline";
    }

    // LineCurve fallback.
    if (c is LineCurve)
      return "line";

    return c.IsClosed ? "closed curve" : "curve";
  }

  internal static bool IsPolylineRectangle(Polyline pl)
  {
    // pl is closed with 4 segments; check all interior angles are 90 degrees.
    for (int i = 0; i < 4; i++)
    {
      Vector3d v1 = pl[(i + 1) % 4] - pl[i];
      Vector3d v2 = pl[(i + 2) % 4] - pl[(i + 1) % 4];
      double len1 = v1.Length;
      double len2 = v2.Length;
      if (len1 < RhinoMath.SqrtEpsilon || len2 < RhinoMath.SqrtEpsilon)
        return false;
      double cosAngle = (v1 * v2) / (len1 * len2);
      if (Math.Abs(cosAngle) > 1e-6)
        return false;
    }
    return true;
  }

  private static bool IsPolylineSquare(Polyline pl)
  {
    double l0 = pl[0].DistanceTo(pl[1]);
    double l1 = pl[1].DistanceTo(pl[2]);
    double l2 = pl[2].DistanceTo(pl[3]);
    double l3 = pl[3].DistanceTo(pl[0]);
    double avg = (l0 + l1 + l2 + l3) / 4.0;
    if (avg < RhinoMath.SqrtEpsilon)
      return false;
    double tol = avg * 1e-6;
    return Math.Abs(l0 - l1) < tol && Math.Abs(l1 - l2) < tol && Math.Abs(l2 - l3) < tol;
  }

  internal static List<CurveInfo> GetInfoCurvesForSelection(IReadOnlyList<RhinoObject> objects, out bool hasSegmentSelection)
  {
    hasSegmentSelection = false;
    var curveInfos = new List<CurveInfo>();

    foreach (var obj in objects)
    {
      var selectedSubObjects = obj.GetSelectedSubObjects();
      if (selectedSubObjects != null && selectedSubObjects.Length > 0)
      {
        Curve[]? segments = null;
        bool addedSubcurve = false;
        foreach (var componentIndex in selectedSubObjects)
        {

          if (TryGetSelectedSubcurve(obj, componentIndex, ref segments, out CurveInfo? curveInfo) && curveInfo != null)
          {
            curveInfos.Add(curveInfo);
            addedSubcurve = true;
          }
        }

        if (segments != null)
        {
          var retained = selectedSubObjects.Where(c => c.ComponentIndexType == ComponentIndexType.PolycurveSegment)
            .Select(c => c.Index).ToHashSet();
          for (int i = 0; i < segments.Length; i++)
            if (!retained.Contains(i)) segments[i].Dispose();
        }

        if (addedSubcurve)
        {
          hasSegmentSelection = true;
          continue;
        }
      }

      if (obj.Geometry is Curve curve)
      {
        curveInfos.Add(new CurveInfo
        {
          Curve = curve,
          ParentObject = obj,
          IsSegment = false,
          SegmentIndex = -1
        });
      }
    }

    return curveInfos;
  }

  private static bool TryGetSelectedSubcurve(RhinoObject obj, ComponentIndex componentIndex, ref Curve[]? segments, out CurveInfo? curveInfo)
  {
    curveInfo = null;
    if (componentIndex.Index < 0)
      return false;

    if (componentIndex.ComponentIndexType == ComponentIndexType.PolycurveSegment
        && obj.Geometry is Curve parentCurve)
    {
      segments ??= DuplicateSelectableSegments(parentCurve);
      if (componentIndex.Index >= segments.Length)
        return false;

      curveInfo = new CurveInfo
      {
        Curve = segments[componentIndex.Index],
        ParentObject = obj,
        IsSegment = true,
        SegmentIndex = componentIndex.Index
      };
      return true;
    }

    if (obj.Geometry is Brep brep &&
        componentIndex.ComponentIndexType == ComponentIndexType.BrepEdge &&
        componentIndex.Index < brep.Edges.Count)
    {
      Curve edgeCurve = brep.Edges[componentIndex.Index].DuplicateCurve();
      curveInfo = new CurveInfo
      {
        Curve = edgeCurve,
        ParentObject = obj,
        IsSegment = true,
        IsEdge = true,
        SegmentIndex = componentIndex.Index
      };
      return true;
    }

    return false;
  }

  internal static Curve[] DuplicateSelectableSegments(Curve curve)
  {
    try
    {
      Curve[]? segments = curve.DuplicateSegments();
      if (segments != null && segments.Length > 0)
        return segments;
    }
    catch (Exception ex)
    {
      Log.Write($"DuplicateSelectableSegments failed for {curve.GetType().Name}: {ex.Message}");
    }

    return Array.Empty<Curve>();
  }

  internal static bool TryGetSelectableSegment(Curve curve, int segmentIndex, out Curve? segment)
  {
    Curve[] segments = DuplicateSelectableSegments(curve);
    if (segmentIndex < 0 || segmentIndex >= segments.Length)
    {
      segment = null;
      return false;
    }

    segment = segments[segmentIndex];
    return true;
  }

  internal static Vector3d GetHorizontalReference(RhinoDoc? doc)
  {
    try
    {
      var view = doc?.Views?.ActiveView;
      if (view != null)
      {
        Vector3d axis = view.ActiveViewport.ConstructionPlane().XAxis;
        if (axis.IsValid && axis.Unitize())
          return axis;
      }
    }
    catch
    {
    }

    return Vector3d.XAxis;
  }

  private static bool IsPerpendicular(Vector3d a, Vector3d b, double angleToleranceRadians)
  {
    double angle = Vector3d.VectorAngle(a, b);
    return Math.Abs(angle - (Math.PI * 0.5)) <= angleToleranceRadians;
  }

  private static bool IsParallel(Vector3d a, Vector3d b, double angleToleranceRadians)
  {
    double angle = Vector3d.VectorAngle(a, b);
    return angle <= angleToleranceRadians || Math.Abs(angle - Math.PI) <= angleToleranceRadians;
  }

  internal static bool TryGetRectangleFrame(
    Curve curve,
    double distanceTolerance,
    double angleToleranceRadians,
    Vector3d horizontalReference,
    out Point3d center,
    out Vector3d widthAxis,
    out Vector3d heightAxis,
    out double width,
    out double height)
  {
    center = Point3d.Unset;
    widthAxis = Vector3d.Unset;
    heightAxis = Vector3d.Unset;
    width = 0.0;
    height = 0.0;

    if (curve == null || !curve.IsClosed)
      return false;

    if (!curve.TryGetPolyline(out Polyline polyline) || !polyline.IsValid || polyline.Count < 4)
      return false;

    var points = polyline.ToList();
    if (points.Count < 4)
      return false;

    if (points[0].DistanceTo(points[^1]) <= distanceTolerance)
      points.RemoveAt(points.Count - 1);

    if (points.Count != 4)
      return false;

    var edges = new Vector3d[4];
    var lengths = new double[4];
    for (int i = 0; i < 4; i++)
    {
      Vector3d edge = points[(i + 1) % 4] - points[i];
      double length = edge.Length;
      if (length <= distanceTolerance)
        return false;

      edge.Unitize();
      edges[i] = edge;
      lengths[i] = length;
    }

    for (int i = 0; i < 4; i++)
    {
      if (!IsPerpendicular(edges[i], edges[(i + 1) % 4], angleToleranceRadians))
        return false;
    }

    if (!IsParallel(edges[0], edges[2], angleToleranceRadians) || !IsParallel(edges[1], edges[3], angleToleranceRadians))
      return false;

    double lengthTolerance = Math.Max(distanceTolerance * 10.0, 1e-6);
    if (Math.Abs(lengths[0] - lengths[2]) > lengthTolerance || Math.Abs(lengths[1] - lengths[3]) > lengthTolerance)
      return false;

    Vector3d planeNormal = Vector3d.CrossProduct(edges[0], edges[1]);
    if (!planeNormal.IsValid || !planeNormal.Unitize())
      return false;

    Vector3d horizontalInPlane = horizontalReference.IsValid ? horizontalReference : Vector3d.XAxis;
    horizontalInPlane -= planeNormal * Vector3d.Multiply(horizontalInPlane, planeNormal);
    if (!horizontalInPlane.IsValid || horizontalInPlane.Length <= RhinoMath.SqrtEpsilon || !horizontalInPlane.Unitize())
      horizontalInPlane = edges[0];

    double scoreA = Math.Abs(Vector3d.Multiply(edges[0], horizontalInPlane));
    double scoreB = Math.Abs(Vector3d.Multiply(edges[1], horizontalInPlane));

    double sideA = (lengths[0] + lengths[2]) * 0.5;
    double sideB = (lengths[1] + lengths[3]) * 0.5;

    if (scoreA >= scoreB)
    {
      width = sideA;
      height = sideB;
      widthAxis = edges[0];
      heightAxis = edges[1];
    }
    else
    {
      width = sideB;
      height = sideA;
      widthAxis = edges[1];
      heightAxis = edges[0];
    }

    center = new Point3d(
      (points[0].X + points[1].X + points[2].X + points[3].X) * 0.25,
      (points[0].Y + points[1].Y + points[2].Y + points[3].Y) * 0.25,
      (points[0].Z + points[1].Z + points[2].Z + points[3].Z) * 0.25);

    return true;
  }

  internal static bool TryGetRectangleDimensions(
    Curve curve,
    double distanceTolerance,
    double angleToleranceRadians,
    Vector3d horizontalReference,
    out double width,
    out double height)
  {
    return TryGetRectangleFrame(
      curve,
      distanceTolerance,
      angleToleranceRadians,
      horizontalReference,
      out _,
      out _,
      out _,
      out width,
      out height);
  }

  internal static Curve BuildRectangleCurve(Point3d center, Vector3d widthAxis, Vector3d heightAxis, double width, double height)
  {
    double halfW = width * 0.5;
    double halfH = height * 0.5;

    Point3d p0 = center - (widthAxis * halfW) - (heightAxis * halfH);
    Point3d p1 = center + (widthAxis * halfW) - (heightAxis * halfH);
    Point3d p2 = center + (widthAxis * halfW) + (heightAxis * halfH);
    Point3d p3 = center - (widthAxis * halfW) + (heightAxis * halfH);
    var polyline = new Polyline(new[] { p0, p1, p2, p3, p0 });
    return new PolylineCurve(polyline);
  }

  internal static bool TryCreateArcWithRadius(Arc arc, double radius, out Arc resizedArc)
  {
    resizedArc = Arc.Unset;
    if (!arc.IsValid || radius <= RhinoMath.ZeroTolerance)
      return false;

    // Arc is a value type — copy it and update only the radius.
    // This preserves the plane (and its start-angle offset), angle domain, and sweep direction.
    var candidate = arc;
    candidate.Radius = radius;
    if (!candidate.IsValid)
      return false;

    resizedArc = candidate;
    return true;
  }

  internal static Curve BuildRegularPolygonCurve(Point3d center, Vector3d firstVertexDir, Vector3d normal, double circumRadius, int sides)
  {
    var pts = new Point3d[sides + 1];
    double angleStep = 2.0 * Math.PI / sides;
    for (int i = 0; i < sides; i++)
    {
      var v = new Vector3d(firstVertexDir);
      v.Rotate(i * angleStep, normal);
      pts[i] = center + v * circumRadius;
    }
    pts[sides] = pts[0];
    return new PolylineCurve(pts);
  }

  internal static bool TryGetRegularPolygon(
    Polyline pl,
    double distTol,
    out int sides,
    out Point3d center,
    out Vector3d firstVertexDir,
    out Vector3d normal,
    out double circumRadius,
    out double apothem)
  {
    sides = 0;
    center = Point3d.Unset;
    firstVertexDir = Vector3d.Zero;
    normal = Vector3d.Zero;
    circumRadius = 0;
    apothem = 0;

    if (!pl.IsValid || !pl.IsClosed)
      return false;

    int n = pl.SegmentCount;
    if (n < 3)
      return false;

    // All segments must have equal length.
    double len0 = pl[0].DistanceTo(pl[1]);
    if (len0 < distTol)
      return false;
    double lenTol = Math.Max(distTol, len0 * 1e-4);
    for (int i = 1; i < n; i++)
    {
      double li = pl[i].DistanceTo(pl[(i + 1) % n]);
      if (Math.Abs(li - len0) > lenTol)
        return false;
    }

    // All interior angles must equal (n-2)*180/n degrees.
    double expectedInteriorDeg = (n - 2) * 180.0 / n;
    double angTolDeg = 1.5;
    for (int i = 0; i < n; i++)
    {
      var incoming = pl[(i + 1) % n] - pl[i];
      var outgoing = pl[(i + 2) % n] - pl[(i + 1) % n];
      if (!incoming.Unitize() || !outgoing.Unitize())
        return false;
      double cosInterior = (-incoming) * outgoing;
      double interiorDeg = RhinoMath.ToDegrees(Math.Acos(Math.Clamp(cosInterior, -1.0, 1.0)));
      if (Math.Abs(interiorDeg - expectedInteriorDeg) > angTolDeg)
        return false;
    }

    // Center = mean of vertices (excluding duplicate closing vertex).
    double cx = 0, cy = 0, cz = 0;
    for (int i = 0; i < n; i++) { cx += pl[i].X; cy += pl[i].Y; cz += pl[i].Z; }
    center = new Point3d(cx / n, cy / n, cz / n);

    // All vertices must be equidistant from center.
    circumRadius = center.DistanceTo(pl[0]);
    if (circumRadius < distTol)
      return false;
    double radTol = Math.Max(distTol, circumRadius * 1e-4);
    for (int i = 1; i < n; i++)
    {
      if (Math.Abs(center.DistanceTo(pl[i]) - circumRadius) > radTol)
        return false;
    }

    // Normal from first two edge vectors.
    var edge0 = pl[1] - pl[0];
    var edge1 = pl[2] - pl[1];
    normal = Vector3d.CrossProduct(edge0, edge1);
    if (!normal.Unitize())
      return false;

    firstVertexDir = pl[0] - center;
    if (!firstVertexDir.Unitize())
      return false;

    Point3d midEdge = pl[0] + (pl[1] - pl[0]) * 0.5;
    apothem = center.DistanceTo(midEdge);
    sides = n;
    return true;
  }

  internal static bool TryGetSegmentLength(Curve parentCurve, int segmentIndex, out double length)
  {
    length = 0.0;
    if (parentCurve is PolyCurve or PolylineCurve)
    {
      Curve[] segments = DuplicateSelectableSegments(parentCurve);
      if (segmentIndex < 0 || segmentIndex >= segments.Length)
        return false;
      length = segments[segmentIndex].GetLength();
      return true;
    }

    return false;
  }
}
