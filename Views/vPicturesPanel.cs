using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.DocObjects;
using Rhino.Render;

namespace vObjectPropertiesPlus.Views;

[SupportedOSPlatform("windows")]
[System.Runtime.InteropServices.Guid("E8B56964-7C65-4CF5-9684-7E95A3A87CA6")]
public sealed class vPicturesPanel : Panel
{
  private readonly PictureEditorControl _editor;
  private readonly HashSet<Guid> _pictureIds = new();
  private readonly HashSet<Guid> _changedPictureIds = new();
  private uint _indexedDocumentSerial;
  private bool _pictureIndexDirty = true;
  private bool _refreshPending;
  private bool _stopped = true;
  private int _lastPictureCount = -1;
  private int _startupRefreshAttempts;
  private uint _startupDocumentSerial;
  private DateTime _nextStartupRefreshUtc;

  public vPicturesPanel()
  {
    _editor = new PictureEditorControl(
      () => RhinoDoc.ActiveDoc,
      () => AllPictures(RhinoDoc.ActiveDoc));
    Log.Write("Background images panel constructed");

    Content = new Scrollable
    {
      Border = BorderType.None,
      ExpandContentHeight = false,
      ExpandContentWidth = true,
      Content = _editor
    };
    MinimumSize = new Size(244, 0);

    Load += (_, _) => Start();
    Shown += (_, _) => BeginStartupRefresh(RhinoDoc.ActiveDoc);
    UnLoad += (_, _) => Stop();
    Start();
  }

  private void Start()
  {
    if (!_stopped)
    {
      BeginStartupRefresh(RhinoDoc.ActiveDoc);
      return;
    }

    _stopped = false;
    _editor.Start();
    RhinoDoc.AddRhinoObject += OnObjectChanged;
    RhinoDoc.DeleteRhinoObject += OnObjectChanged;
    RhinoDoc.UndeleteRhinoObject += OnObjectChanged;
    RhinoDoc.ReplaceRhinoObject += OnObjectReplaced;
    RhinoDoc.ModifyObjectAttributes += OnObjectAttributesModified;
    RhinoDoc.EndOpenDocument += OnDocumentOpened;
    RhinoDoc.EndOpenDocumentInitialViewUpdate += OnDocumentOpened;
    RhinoDoc.ActiveDocumentChanged += OnDocumentChanged;
    RhinoDoc.CloseDocument += OnDocumentChanged;
    RhinoDoc.RenderMaterialsTableEvent += OnRenderContentTableChanged;
    RhinoDoc.RenderTextureTableEvent += OnRenderContentTableChanged;
    RhinoApp.RdkNewDocument += OnRdkDocumentReady;
    RhinoApp.Idle += OnRhinoIdle;
    Log.Write("Background images panel started");
    BeginStartupRefresh(RhinoDoc.ActiveDoc);
  }

  private IReadOnlyList<RhinoObject> AllPictures(RhinoDoc? doc)
  {
    if (doc == null)
    {
      _indexedDocumentSerial = 0;
      _pictureIds.Clear();
      _changedPictureIds.Clear();
      return Array.Empty<RhinoObject>();
    }
    if (_pictureIndexDirty || _indexedDocumentSerial != doc.RuntimeSerialNumber)
    {
      _pictureIds.Clear();
      foreach (var obj in doc.Objects.GetObjectList(ObjectType.AnyObject))
        if (obj != null && PictureEditorControl.IsPictureObject(obj))
          _pictureIds.Add(obj.Id);
      _pictureIndexDirty = false;
      _indexedDocumentSerial = doc.RuntimeSerialNumber;
    }
    else
    {
      foreach (Guid id in _changedPictureIds)
      {
        if (doc.Objects.FindId(id) is { IsDeleted: false } obj && PictureEditorControl.IsPictureObject(obj))
          _pictureIds.Add(id);
        else
          _pictureIds.Remove(id);
      }
    }
    _changedPictureIds.Clear();
    var pictures = new List<RhinoObject>(_pictureIds.Count);
    foreach (Guid id in _pictureIds)
      if (doc.Objects.FindId(id) is { IsDeleted: false, RenderMaterial: not null } picture)
        pictures.Add(picture);
    return pictures;
  }

  private void QueueObjectChange(RhinoDoc? doc, Guid id, RhinoObject? candidate, bool pictureMaterialChanged = false)
  {
    if (_stopped || doc == null || doc.RuntimeSerialNumber != _indexedDocumentSerial || id == Guid.Empty)
      return;
    if (!pictureMaterialChanged && !_pictureIds.Contains(id) && !_changedPictureIds.Contains(id) &&
      (candidate == null || candidate.IsDeleted || !PictureEditorControl.IsPictureObject(candidate)))
      return;
    _changedPictureIds.Add(id);
    QueueRefresh(doc);
  }

  private void OnObjectChanged(object? sender, RhinoObjectEventArgs e)
    => QueueObjectChange(e.TheObject?.Document ?? RhinoDoc.ActiveDoc, e.ObjectId, e.TheObject);

  private void OnObjectReplaced(object? sender, RhinoReplaceObjectEventArgs e)
  {
    var doc = e.NewRhinoObject?.Document ?? e.OldRhinoObject?.Document ?? RhinoDoc.ActiveDoc;
    if (e.OldRhinoObject is { } oldObject)
      QueueObjectChange(doc, oldObject.Id, null);
    if (e.NewRhinoObject is { } newObject)
      QueueObjectChange(doc, newObject.Id, newObject);
  }

  private void OnObjectAttributesModified(object? sender, RhinoModifyObjectAttributesEventArgs e)
  {
    if (!_editor.IsApplying)
      QueueObjectChange(e.Document, e.RhinoObject?.Id ?? Guid.Empty, e.RhinoObject);
  }

  private void OnDocumentOpened(object? sender, DocumentOpenEventArgs e)
    => BeginStartupRefresh(e.Document);

  private void OnDocumentChanged(object? sender, DocumentEventArgs e)
    => BeginStartupRefresh(RhinoDoc.ActiveDoc);

  private void OnRdkDocumentReady(object? sender, EventArgs e)
    => BeginStartupRefresh(RhinoDoc.ActiveDoc);

  private void OnRenderContentTableChanged(object? sender,
    RhinoDoc.RenderContentTableEventArgs e)
  {
    if (e is RhinoDoc.RenderMaterialAssignmentChangedEventArgs assignment)
    {
      if (assignment.IsObject)
        QueueObjectChange(e.Document, assignment.ObjectId, e.Document.Objects.FindId(assignment.ObjectId),
          assignment.NewRenderMaterial != Guid.Empty &&
          e.Document.RenderMaterials.Find(assignment.NewRenderMaterial)?.TypeId == RenderMaterial.PictureMaterialGuid);
      return;
    }
    if (e.Document.RuntimeSerialNumber == RhinoDoc.ActiveDoc?.RuntimeSerialNumber)
      BeginStartupRefresh(e.Document);
  }

  private void BeginStartupRefresh(RhinoDoc? doc)
  {
    if (_stopped)
      return;
    _pictureIndexDirty = true;
    _startupRefreshAttempts = 30;
    _startupDocumentSerial = doc?.RuntimeSerialNumber ?? 0;
    _nextStartupRefreshUtc = DateTime.MinValue;
    QueueRefresh(doc);
  }

  private void OnRhinoIdle(object? sender, EventArgs e)
  {
    if (_stopped || _startupRefreshAttempts <= 0
      || DateTime.UtcNow < _nextStartupRefreshUtc)
      return;

    _startupRefreshAttempts--;
    // A document loaded before RDK may not expose any picture candidates on the first pass.
    if (_pictureIds.Count == 0)
      _pictureIndexDirty = true;
    _nextStartupRefreshUtc = DateTime.UtcNow.AddSeconds(0.5);
    RhinoDoc? doc = _startupDocumentSerial == 0
      ? RhinoDoc.ActiveDoc
      : RhinoDoc.FromRuntimeSerialNumber(_startupDocumentSerial);
    QueueRefresh(doc ?? RhinoDoc.ActiveDoc);
  }

  internal void RefreshForDocument(RhinoDoc? doc) => BeginStartupRefresh(doc);

  private void QueueRefresh(RhinoDoc? doc)
  {
    if (_stopped || _refreshPending)
      return;
    _refreshPending = true;
    Application.Instance.AsyncInvoke(() =>
    {
      _refreshPending = false;
      if (_stopped)
        return;
      RhinoDoc? activeDoc = RhinoDoc.ActiveDoc ?? doc;
      IReadOnlyList<RhinoObject> pictures = AllPictures(activeDoc);
      if (pictures.Count > 0)
        _startupRefreshAttempts = 0;
      if (_lastPictureCount != pictures.Count)
      {
        _lastPictureCount = pictures.Count;
        Log.Write($"Background images panel refresh: pictures={pictures.Count}");
      }
      _editor.Update(activeDoc, pictures);
    });
  }

  private void Stop()
  {
    if (_stopped)
      return;
    _stopped = true;
    _refreshPending = false;
    _pictureIndexDirty = true;
    _indexedDocumentSerial = 0;
    _pictureIds.Clear();
    _changedPictureIds.Clear();
    _editor.Stop();
    RhinoDoc.AddRhinoObject -= OnObjectChanged;
    RhinoDoc.DeleteRhinoObject -= OnObjectChanged;
    RhinoDoc.UndeleteRhinoObject -= OnObjectChanged;
    RhinoDoc.ReplaceRhinoObject -= OnObjectReplaced;
    RhinoDoc.ModifyObjectAttributes -= OnObjectAttributesModified;
    RhinoDoc.EndOpenDocument -= OnDocumentOpened;
    RhinoDoc.EndOpenDocumentInitialViewUpdate -= OnDocumentOpened;
    RhinoDoc.ActiveDocumentChanged -= OnDocumentChanged;
    RhinoDoc.CloseDocument -= OnDocumentChanged;
    RhinoDoc.RenderMaterialsTableEvent -= OnRenderContentTableChanged;
    RhinoDoc.RenderTextureTableEvent -= OnRenderContentTableChanged;
    RhinoApp.RdkNewDocument -= OnRdkDocumentReady;
    RhinoApp.Idle -= OnRhinoIdle;
    Log.Write("Background images panel stopped");
  }
}
