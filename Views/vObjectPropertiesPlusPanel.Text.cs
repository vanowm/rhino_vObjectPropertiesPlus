using System.Reflection;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.UI;
using Rhino.UI.ObjectProperties;
using vObjectPropertiesPlus.Helpers;

namespace vObjectPropertiesPlus.Views;

public sealed partial class vObjectPropertiesPlusPanel
{
  private void ResetTextContentEditState()
  {
    _textContentTimer.Stop();
    _textContentUserEditing = false;
    _textContentDirty = false;
    _textContentBaseline = string.Empty;
    _textContentMixed = false;
  }

  private static ToggleButton MakeToggleButton(string text, int width = 22, int height = 18)
    => new ToggleButton { Text = text, Width = width, Height = height };

  private TableRow NewTextAlignRow()
  {
    var row = new StackLayout
    {
      Orientation = Orientation.Horizontal,
      Spacing = 2,
      Items =
      {
        new StackLayoutItem(_textAlignLeftBtn, false),
        new StackLayoutItem(_textAlignCenterBtn, false),
        new StackLayoutItem(_textAlignRightBtn, false),
        new StackLayoutItem(_textAlignAutoBtn, false),
        new StackLayoutItem(new Panel { Width = 6 }, false),
        new StackLayoutItem(_textVAlignTopBtn, false),
        new StackLayoutItem(_textVAlignMiddleBtn, false),
        new StackLayoutItem(_textVAlignBottomBtn, false),
      }
    };
    return NewBorderedRow(new Label { Text = "Alignment", Width = LabelWidth }, row);
  }

  private TableRow NewTextStyleRow()
  {
    var row = new StackLayout
    {
      Orientation = Orientation.Horizontal,
      Spacing = 2,
      Items =
      {
        new StackLayoutItem(_textBoldBtn, false),
        new StackLayoutItem(_textItalicBtn, false),
        new StackLayoutItem(_textUnderlineBtn, false),
      }
    };
    return NewBorderedRow(new Label { Text = "Style", Width = LabelWidth }, row);
  }

  private static DimensionStyle GetEffectiveTextDimStyle(AnnotationBase annotation, RhinoDoc? doc)
  {
    if (doc == null) return new DimensionStyle();
    var baseId = annotation.DimensionStyleId != Guid.Empty ? annotation.DimensionStyleId : doc.DimStyles.Current.Id;
    var parent = doc.DimStyles.FindId(baseId) ?? doc.DimStyles.Current;
    return annotation.GetDimensionStyle(parent);
  }

  private static bool IsTextRelatedGeometry(GeometryBase geometry)
  {
    return geometry is TextEntity
      || geometry is TextDot
      || geometry is Leader
      || geometry is Dimension;
  }

  private static bool SupportsTextAlignment(GeometryBase geometry)
  {
    return geometry is TextEntity || geometry is Leader;
  }

  private static string TextRelatedContent(GeometryBase geometry)
  {
    return geometry switch
    {
      TextDot dot when !string.IsNullOrEmpty(dot.SecondaryText) => $"{dot.Text}\n{dot.SecondaryText}",
      TextDot dot => dot.Text ?? string.Empty,
      Dimension dimension => dimension.TextFormula ?? dimension.PlainUserText ?? string.Empty,
      AnnotationBase annotation => annotation.PlainText ?? string.Empty,
      _ => string.Empty
    };
  }

  private static void SetTextRelatedContent(GeometryBase geometry, string content)
  {
    switch (geometry)
    {
      case TextDot dot:
        string normalized = NormalizeTextLineEndings(content);
        int lineBreak = normalized.IndexOf('\n');
        dot.Text = lineBreak < 0 ? normalized : normalized[..lineBreak];
        dot.SecondaryText = lineBreak < 0 ? string.Empty : normalized[(lineBreak + 1)..];
        break;
      case Dimension dimension:
        dimension.TextFormula = content;
        break;
      case AnnotationBase annotation:
        annotation.PlainText = content;
        break;
    }
  }

  private void ApplyToTextRelatedObjects(Func<GeometryBase, bool> appliesTo,
    Action<GeometryBase> apply, bool refresh = true)
  {
    if (_doc == null) return;
    uint undoRecord = _doc.BeginUndoRecord("Properties+ Text");
    bool changed = false;
    try
    {
      foreach (var obj in SelectedRhinoObjects())
      {
        if (!appliesTo(obj.Geometry)) continue;
        var duplicate = obj.Geometry.Duplicate();
        if (duplicate == null) continue;
        apply(duplicate);
        if (_doc.Objects.Replace(obj.Id, duplicate, false)) changed = true;
      }
    }
    finally
    {
      if (undoRecord != 0) _doc.EndUndoRecord(undoRecord);
    }
    if (changed)
    {
      if (_focusHighlightConduit.Enabled && _focusedObjectId != Guid.Empty)
      {
        var fresh = _doc.Objects.FindId(_focusedObjectId);
        if (fresh != null) _focusHighlightConduit.SetObject(fresh);
      }
      _doc.Views.Redraw();
      if (refresh)
        RefreshFromCurrentSelection();
    }
  }

  private static Control? CreateNativeTextObjectPanel()
  {
    try
    {
      var assembly = Assembly.Load(new AssemblyName("Rhino.UI"));
      Type? panelType = assembly.GetType("Rhino.UI.Controls.RTextObjectPanel");
      var panel = panelType == null
        ? null
        : Activator.CreateInstance(panelType, false, true, false) as Control;
      if (panel == null)
        return null;

      foreach (string methodName in new[]
      {
        "EnableAnnotationStyleUI",
        "EnableMaskUI",
        "EnableModelSpaceScaleUI",
        "EnableTextFieldUI",
        "EnableUnderlineUI"
      })
      {
        panelType!.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
          ?.Invoke(panel, new object[] { true });
      }
      return panel;
    }
    catch (Exception ex)
    {
      Log.Write($"CreateNativeTextObjectPanel failed: {ex}");
      return null;
    }
  }

  private static (string Key, string PanelTypeName, string ViewModelTypeName,
    Type ArrayElementType, object[] PanelArguments)? NativeDimensionLeaderPanelSpec(
      IReadOnlyList<RhinoObject> objects)
  {
    if (objects.Count == 0)
      return null;

    bool useV9 = RhinoApp.Version.Major >= 9;
    if (objects.All(obj => obj is LinearDimensionObject))
      return (useV9 ? "LinearDimensionV9" : "LinearDimension",
        useV9 ? "Rhino.UI.Controls.LinearDimensionV9Panel" : "Rhino.UI.Controls.LinearDimensionPanel",
        useV9 ? "Rhino.UI.ViewModels.LinearDimensionV9ViewModel" : "Rhino.UI.ViewModels.LinearDimensionViewModel",
        typeof(LinearDimensionObject), new object[] { true });
    if (objects.All(obj => obj is AngularDimensionObject))
      return (useV9 ? "AngularDimensionV9" : "AngularDimension",
        useV9 ? "Rhino.UI.Controls.AngularDimensionV9Panel" : "Rhino.UI.Controls.AngularDimensionPanel",
        useV9 ? "Rhino.UI.ViewModels.AngularDimensionV9ViewModel" : "Rhino.UI.ViewModels.AngularDimensionViewModel",
        typeof(AngularDimensionObject), new object[] { true });
    if (objects.All(obj => obj is RadialDimensionObject))
      return (useV9 ? "RadialDimensionV9" : "RadialDimension",
        useV9 ? "Rhino.UI.Controls.RadialDimensionV9Panel" : "Rhino.UI.Controls.RadialDimensionPanel",
        useV9 ? "Rhino.UI.ViewModels.RadialDimensionV9ViewModel" : "Rhino.UI.ViewModels.RadialDimensionViewModel",
        typeof(RadialDimensionObject), new object[] { true });
    if (objects.All(obj => obj is OrdinateDimensionObject))
      return (useV9 ? "OrdinateDimensionV9" : "OrdinateDimension",
        useV9 ? "Rhino.UI.Controls.OrdinateDimensionV9Panel" : "Rhino.UI.Controls.OrdinateDimensionPanel",
        useV9 ? "Rhino.UI.ViewModels.OrdinateDimensionV9ViewModel" : "Rhino.UI.ViewModels.OrdinateDimensionViewModel",
        typeof(OrdinateDimensionObject), new object[] { true });
    if (objects.All(obj => obj is CentermarkObject))
      return ("CentermarkDimension",
        "Rhino.UI.Controls.CentermarkDimensionPanel",
        "Rhino.UI.ViewModels.CentermarkDimensionViewModel",
        typeof(CentermarkObject), new object[] { true });
    if (objects.All(obj => obj is LeaderObject))
      return (useV9 ? "LeaderV9" : "Leader",
        useV9 ? "Rhino.UI.Controls.LeaderV9Panel" : "Rhino.UI.Controls.RLeaderPanel",
        useV9 ? "Rhino.UI.ViewModels.LeaderV9ViewModel" : "Rhino.UI.ViewModels.RLeaderViewModel",
        typeof(AnnotationObjectBase), new object[] { false, true });

    return null;
  }

  private static Control? CreateNativeDimensionLeaderPanel(
    Assembly assembly, string panelTypeName, object[] panelArguments)
  {
    Type? panelType = assembly.GetType(panelTypeName);
    var panel = panelType == null
      ? null
      : Activator.CreateInstance(panelType, panelArguments) as Control;
    if (panel == null)
      return null;

    foreach (string methodName in new[]
    {
      "EnableAnnotationStyleUI",
      "EnableMaskUI",
      "EnableModelSpaceScaleUI",
      "EnableTextFieldUI",
      "EnableUnderlineUI"
    })
    {
      panelType!.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
        ?.Invoke(panel, new object[] { true });
    }

    return panel;
  }

  private bool TryUpdateNativeDimensionLeaderPanel(
    IReadOnlyList<RhinoObject> objects, RhinoDoc? doc)
  {
    if (doc == null)
      return false;

    var spec = NativeDimensionLeaderPanelSpec(objects);
    if (spec == null)
      return false;

    try
    {
      var assembly = Assembly.Load(new AssemblyName("Rhino.UI"));
      if (!_nativeDimensionLeaderPanels.TryGetValue(spec.Value.Key, out Control? panel))
      {
        panel = CreateNativeDimensionLeaderPanel(
          assembly, spec.Value.PanelTypeName, spec.Value.PanelArguments);
        if (panel == null)
          return false;
        _nativeDimensionLeaderPanels.Add(spec.Value.Key, panel);
      }

      Type? viewModelType = assembly.GetType(spec.Value.ViewModelTypeName);
      Type? cepType = assembly.GetType("Rhino.UI.ViewModels.Cep");
      if (viewModelType == null || cepType == null)
        return false;

      Array annotationObjects = Array.CreateInstance(spec.Value.ArrayElementType, objects.Count);
      for (int i = 0; i < objects.Count; i++)
        annotationObjects.SetValue(objects[i], i);

      object propertiesMode = Enum.Parse(cepType, "Properties");
      ConstructorInfo? constructor = viewModelType
        .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(candidate =>
        {
          var parameters = candidate.GetParameters();
          return parameters.Length == 4
            && parameters[0].ParameterType == typeof(uint)
            && parameters[1].ParameterType == typeof(RhinoDoc)
            && parameters[2].ParameterType == annotationObjects.GetType()
            && parameters[3].ParameterType == cepType;
        });
      object? viewModel = constructor?.Invoke(new object[] { 0u, doc, annotationObjects, propertiesMode });
      if (viewModel == null)
        return false;

      MethodInfo? setDataContext = panel.GetType()
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .FirstOrDefault(method => method.Name == "SetDataContext"
          && method.GetParameters().Length == 1
          && method.GetParameters()[0].ParameterType.IsInstanceOfType(viewModel));
      if (setDataContext != null)
        setDataContext.Invoke(panel, new[] { viewModel });
      else
        panel.DataContext = viewModel;

      (_nativeDimensionLeaderViewModel as IDisposable)?.Dispose();
      _nativeDimensionLeaderViewModel = viewModel;
      if (!ReferenceEquals(_nativeDimensionLeaderPanelContent.Content, panel))
        _nativeDimensionLeaderPanelContent.Content = panel;
      RestoreNativeEditorHeight(panel, "Panel.DimensionLeaderEditorHeight");
      return true;
    }
    catch (Exception ex)
    {
      Log.Write($"TryUpdateNativeDimensionLeaderPanel failed: {ex}");
      return false;
    }
  }

  private bool TryUpdateNativeTextObjectPanel(IReadOnlyList<RhinoObject> objects, RhinoDoc? doc, int textRelatedCount)
  {
    if (_nativeTextPanel == null || doc == null)
      return false;

    var textObjects = objects.OfType<TextObject>().ToList();
    if (textObjects.Count == 0 || textObjects.Count != textRelatedCount)
      return false;

    // Frame and attribute updates can refresh the same title while a new line is still being entered.
    if (_nativeTextViewModel != null && _nativeTextBoundDocSerial == doc.RuntimeSerialNumber
      && _nativeTextBoundObjectIds.SetEquals(textObjects.Select(obj => obj.Id))
      && _nativeTextPanel.ControlObject is System.Windows.UIElement { IsKeyboardFocusWithin: true })
      return true;

    try
    {
      var assembly = _nativeTextPanel.GetType().Assembly;
      Type? viewModelType = assembly.GetType("Rhino.UI.ViewModels.RTextViewModel");
      Type? cepType = assembly.GetType("Rhino.UI.ViewModels.Cep");
      if (viewModelType == null || cepType == null)
        return false;

      var annotationObjects = Array.CreateInstance(typeof(AnnotationObjectBase), textObjects.Count);
      for (int i = 0; i < textObjects.Count; i++)
        annotationObjects.SetValue(textObjects[i], i);

      object propertiesMode = Enum.Parse(cepType, "Properties");
      ConstructorInfo? constructor = viewModelType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(candidate =>
        {
          var parameters = candidate.GetParameters();
          return parameters.Length == 4
            && parameters[0].ParameterType == typeof(uint)
            && parameters[1].ParameterType == typeof(RhinoDoc)
            && parameters[2].ParameterType == typeof(AnnotationObjectBase[])
            && parameters[3].ParameterType == cepType;
        });
      object? viewModel = constructor?.Invoke(new object[] { 0u, doc, annotationObjects, propertiesMode });
      if (viewModel == null)
        return false;

      MethodInfo? setDataContext = _nativeTextPanel.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .FirstOrDefault(method => method.Name == "SetDataContext" && method.GetParameters().Length == 1);
      if (setDataContext != null)
        setDataContext.Invoke(_nativeTextPanel, new[] { viewModel });
      else
        _nativeTextPanel.DataContext = viewModel;

      (_nativeTextViewModel as IDisposable)?.Dispose();
      _nativeTextViewModel = viewModel;
      _nativeTextBoundDocSerial = doc.RuntimeSerialNumber;
      _nativeTextBoundObjectIds.Clear();
      _nativeTextBoundObjectIds.UnionWith(textObjects.Select(obj => obj.Id));
      RestoreNativeEditorHeight(_nativeTextPanel, NativeTextEditorHeightKey);
      return true;
    }
    catch (Exception ex)
    {
      Log.Write($"TryUpdateNativeTextObjectPanel failed: {ex}");
      return false;
    }
  }

  private void UpdateTextSection(List<RhinoObject> objectList, RhinoDoc? doc)
  {
    var textGeometries = objectList
      .Select(o => o.Geometry)
      .Where(IsTextRelatedGeometry)
      .ToList();
    bool hasText = textGeometries.Count > 0;
    bool useNativeTextPanel = hasText && TryUpdateNativeTextObjectPanel(objectList, doc, textGeometries.Count);
    bool useNativeDimensionLeaderPanel = hasText
      && !useNativeTextPanel
      && TryUpdateNativeDimensionLeaderPanel(objectList, doc);
    _nativeTextPanelHost.Visible = useNativeTextPanel;
    _nativeDimensionLeaderPanelHost.Visible = useNativeDimensionLeaderPanel;
    if (!useNativeDimensionLeaderPanel && _nativeDimensionLeaderViewModel != null)
    {
      (_nativeDimensionLeaderViewModel as IDisposable)?.Dispose();
      _nativeDimensionLeaderViewModel = null;
    }
    _textSection.Visible = hasText && !useNativeTextPanel && !useNativeDimensionLeaderPanel;
    if (!hasText || useNativeTextPanel || useNativeDimensionLeaderPanel)
    {
      ResetTextContentEditState();
      return;
    }

    bool prevUpdatingUi = _isUpdatingUi;
    _isUpdatingUi = true;
    try
    {
      var annotations = textGeometries.OfType<AnnotationBase>().ToList();
      var textDots = textGeometries.OfType<TextDot>().ToList();
      var fontNames = textGeometries.Select(geometry => geometry switch
      {
        TextDot dot => dot.FontFace ?? string.Empty,
        AnnotationBase annotation => annotation.FirstCharFont?.EnglishFamilyName
          ?? annotation.Font?.EnglishFamilyName
          ?? string.Empty,
        _ => string.Empty
      }).Distinct().Take(2).ToList();
      string fontKey = fontNames.Count == 1 ? fontNames[0] : "";
      _textFontDrop.SelectedKey = fontKey;
      SetControlEnabled(_textFontDrop, true);

      var modelUnits = doc?.ModelUnitSystem ?? UnitSystem.None;
      var units = GetSelectedUnitSystem(_textHeightUnitDrop, doc);
      bool dotsOnly = textDots.Count == textGeometries.Count;
      bool annotationsOnly = annotations.Count == textGeometries.Count;
      _textHeightLabel.Text = dotsOnly ? "Font size" : "Height";
      _textHeightUnitDrop.Visible = !dotsOnly;
      _textHeightUnitDrop.Enabled = annotationsOnly;
      _textHeightStepper.Enabled = dotsOnly || annotationsOnly;
      _textHeightStepper.DecimalPlaces = dotsOnly ? 0 : 4;
      _textHeightStepper.Increment = dotsOnly ? 1 : 0.1;

      var heights = dotsOnly
        ? textDots.Select(dot => (double)dot.FontHeight).ToList()
        : annotationsOnly
          ? annotations.Select(annotation =>
          {
            double height = annotation.TextHeight;
            if (height <= 0) height = GetEffectiveTextDimStyle(annotation, doc).TextHeight;
            return ConvertLength(height, modelUnits, units);
          }).ToList()
          : new List<double>();
      bool heightsSame = heights.Count > 0 && heights.All(h => RhinoMath.EpsilonEquals(h, heights[0], RhinoMath.SqrtEpsilon));
      if (!_textHeightUserEditing)
        _textHeightStepper.Value = heightsSame ? heights[0] : 0;

      var alignmentGeometries = textGeometries.Where(SupportsTextAlignment).ToList();
      bool hasAlignment = alignmentGeometries.Count > 0;
      var hAligns = alignmentGeometries.Select(geometry => geometry switch
      {
        TextEntity text => text.TextHorizontalAlignment,
        Leader leader => leader.LeaderTextHorizontalAlignment,
        _ => TextHorizontalAlignment.Auto
      }).Distinct().Take(2).ToList();
      SetControlEnabled(_textAlignLeftBtn, hasAlignment);
      SetControlEnabled(_textAlignCenterBtn, hasAlignment);
      SetControlEnabled(_textAlignRightBtn, hasAlignment);
      SetControlEnabled(_textAlignAutoBtn, hasAlignment);
      _textAlignLeftBtn.Checked = hAligns.Count == 1 && hAligns[0] == TextHorizontalAlignment.Left;
      _textAlignCenterBtn.Checked = hAligns.Count == 1 && hAligns[0] == TextHorizontalAlignment.Center;
      _textAlignRightBtn.Checked = hAligns.Count == 1 && hAligns[0] == TextHorizontalAlignment.Right;
      _textAlignAutoBtn.Checked = hAligns.Count == 1 && hAligns[0] == TextHorizontalAlignment.Auto;
      _textContentArea.TextAlignment = hAligns.Count == 1 && hAligns[0] == TextHorizontalAlignment.Center
        ? TextAlignment.Center
        : hAligns.Count == 1 && hAligns[0] == TextHorizontalAlignment.Right
          ? TextAlignment.Right
          : TextAlignment.Left;

      var vAligns = alignmentGeometries.Select(geometry => geometry switch
      {
        TextEntity text => text.TextVerticalAlignment,
        Leader leader => leader.LeaderTextVerticalAlignment,
        _ => TextVerticalAlignment.Middle
      }).Distinct().Take(2).ToList();
      SetControlEnabled(_textVAlignTopBtn, hasAlignment);
      SetControlEnabled(_textVAlignMiddleBtn, hasAlignment);
      SetControlEnabled(_textVAlignBottomBtn, hasAlignment);
      _textVAlignTopBtn.Checked = vAligns.Count == 1 && vAligns[0] == TextVerticalAlignment.Top;
      _textVAlignMiddleBtn.Checked = vAligns.Count == 1 && vAligns[0] == TextVerticalAlignment.Middle;
      _textVAlignBottomBtn.Checked = vAligns.Count == 1 && vAligns[0] == TextVerticalAlignment.Bottom;

      bool hasStyle = annotations.Count > 0;
      SetControlEnabled(_textBoldBtn, hasStyle);
      SetControlEnabled(_textItalicBtn, hasStyle);
      SetControlEnabled(_textUnderlineBtn, hasStyle);
      _textAlignStylePanel.Visible = hasAlignment || hasStyle;
      var bolds = annotations.Select(annotation => annotation.IsAllBold()).Distinct().Take(2).ToList();
      var italics = annotations.Select(annotation => annotation.IsAllItalic()).Distinct().Take(2).ToList();
      var underlines = annotations.Select(annotation => annotation.IsAllUnderlined()).Distinct().Take(2).ToList();
      _textBoldBtn.Checked = bolds.Count == 1 && bolds[0];
      _textItalicBtn.Checked = italics.Count == 1 && italics[0];
      _textUnderlineBtn.Checked = underlines.Count == 1 && underlines[0];

      bool tb = bolds.Count == 1 && bolds[0];
      bool ti = italics.Count == 1 && italics[0];
      bool tu = underlines.Count == 1 && underlines[0];
      string tf = fontKey.Length > 0 ? fontKey : new Eto.Drawing.Font(SystemFont.Default).FamilyName;
      var ts = (tb ? FontStyle.Bold : FontStyle.None) | (ti ? FontStyle.Italic : FontStyle.None);
      _textContentArea.Font = new Eto.Drawing.Font(tf, 9f, ts, tu ? FontDecoration.Underline : FontDecoration.None);

      UpdateTextContentValue(textGeometries);
    }
    finally
    {
      _isUpdatingUi = prevUpdatingUi;
    }
  }

  private void UpdateTextContentValue(IReadOnlyList<GeometryBase> textGeometries)
  {
    var contents = textGeometries.Select(geometry => NormalizeTextLineEndings(TextRelatedContent(geometry)))
      .Distinct(StringComparer.Ordinal).Take(2).ToList();
    string contentText = contents.Count == 1 ? contents[0] : VariesText;
    if (TextContentEquivalent(_textContentArea.Text ?? "", contentText))
      _textContentDirty = false;
    // Rhino may omit an unfinished trailing paragraph after the debounce commit; keep the editor draft until blur.
    if (_textContentUserEditing)
      return;

    _textContentBaseline = contentText;
    _textContentMixed = contents.Count > 1;
    _textContentDirty = false;
    _textContentTimer.Stop();
    SetTextAreaTextPreservingSelection(_textContentArea, contentText);
  }

  private static void SetTextAreaTextPreservingSelection(TextArea textArea, string text)
  {
    if (textArea.Text == text) return;

    var oldSelection = textArea.Selection;
    int oldCaret = textArea.CaretIndex;
    textArea.Text = text;

    int maxIndex = Math.Max(0, text.Length);
    int selectionStart = Math.Min(Math.Max(oldSelection.Start, 0), maxIndex);
    int selectionEnd = Math.Min(Math.Max(oldSelection.End, 0), maxIndex);

    if (selectionStart > selectionEnd)
    {
      int temp = selectionStart;
      selectionStart = selectionEnd;
      selectionEnd = temp;
    }

    textArea.Selection = new Range<int>(selectionStart, selectionEnd);
    textArea.CaretIndex = Math.Min(Math.Max(oldCaret, 0), maxIndex);
  }

  private void OnTextContentGotFocus()
  {
    _textContentUserEditing = true;
    if (_textContentMixed && TextContentEquivalent(_textContentArea.Text ?? "", _textContentBaseline))
      _textContentArea.SelectAll();
  }

  private void OnTextContentChanged()
  {
    if (_isUpdatingUi)
      return;

    _textContentDirty = !TextContentEquivalent(_textContentArea.Text ?? "", _textContentBaseline);
    _textContentTimer.Stop();
    if (!_textContentDirty)
      return;

    _lastUserEditMs = System.Environment.TickCount64;
    _textContentUserEditing = true;
    _textContentTimer.Start();
  }

  private void OnTextContentLostFocus()
  {
    if (_isUpdatingUi)
      return;

    _textContentTimer.Stop();
    ApplyTextContent();
    _textContentUserEditing = false;
    _textContentDirty = false;
  }

  private static bool TextContentEquivalent(string a, string b)
  {
    return string.Equals(NormalizeTextLineEndings(a), NormalizeTextLineEndings(b), StringComparison.Ordinal);
  }

  private static string NormalizeTextLineEndings(string text)
  {
    return text.Replace("\r\n", "\n").Replace('\r', '\n');
  }

  private void ApplyTextFont()
  {
    if (_isUpdatingUi || _doc == null) return;
    string face = _textFontDrop.SelectedKey ?? "";
    if (string.IsNullOrEmpty(face)) return;
    ApplyToTextRelatedObjects(IsTextRelatedGeometry, geometry =>
    {
      if (geometry is TextDot dot)
        dot.FontFace = face;
      else if (geometry is AnnotationBase annotation)
        annotation.SetFacename(true, face);
    });
  }

  private void ApplyTextHeight()
  {
    if (_isUpdatingUi || _doc == null) return;
    double h = _textHeightStepper.Value;
    if (h <= 0) return;
    var modelUnits = _doc.ModelUnitSystem;
    var units = GetSelectedUnitSystem(_textHeightUnitDrop, _doc);
    var selectedTextGeometries = SelectedRhinoObjects()
      .Select(o => o.Geometry)
      .Where(IsTextRelatedGeometry)
      .ToList();
    bool dotsOnly = selectedTextGeometries.Count > 0
      && selectedTextGeometries.All(geometry => geometry is TextDot);
    bool annotationsOnly = selectedTextGeometries.Count > 0
      && selectedTextGeometries.All(geometry => geometry is AnnotationBase);
    if (!dotsOnly && !annotationsOnly) return;

    // ValueChanged fires on every keystroke; refreshing here would replace a partial value.
    if (dotsOnly)
    {
      int fontHeight = Math.Max(1, (int)Math.Round(h));
      ApplyToTextRelatedObjects(geometry => geometry is TextDot,
        geometry => ((TextDot)geometry).FontHeight = fontHeight, refresh: false);
    }
    else
    {
      double hModel = ConvertLength(h, units, modelUnits);
      ApplyToTextRelatedObjects(geometry => geometry is AnnotationBase,
        geometry => ((AnnotationBase)geometry).TextHeight = Math.Max(hModel, RhinoMath.ZeroTolerance),
        refresh: false);
    }
  }

  private void ApplyTextHAlignment(TextHorizontalAlignment alignment)
  {
    if (_isUpdatingUi || _doc == null) return;
    ApplyToTextRelatedObjects(SupportsTextAlignment, geometry =>
    {
      if (geometry is TextEntity text)
        text.TextHorizontalAlignment = alignment;
      else if (geometry is Leader leader)
        leader.LeaderTextHorizontalAlignment = alignment;
    });
  }

  private void ApplyTextVAlignment(TextVerticalAlignment alignment)
  {
    if (_isUpdatingUi || _doc == null) return;
    ApplyToTextRelatedObjects(SupportsTextAlignment, geometry =>
    {
      if (geometry is TextEntity text)
        text.TextVerticalAlignment = alignment;
      else if (geometry is Leader leader)
        leader.LeaderTextVerticalAlignment = alignment;
    });
  }

  private void ApplyTextBold()
  {
    if (_isUpdatingUi || _doc == null) return;
    var annotations = SelectedRhinoObjects().Select(o => o.Geometry).OfType<AnnotationBase>().ToList();
    if (annotations.Count == 0) return;
    bool allBold = annotations.All(annotation => annotation.IsAllBold());
    ApplyToTextRelatedObjects(geometry => geometry is AnnotationBase,
      geometry => ((AnnotationBase)geometry).SetBold(!allBold));
  }

  private void ApplyTextItalic()
  {
    if (_isUpdatingUi || _doc == null) return;
    var annotations = SelectedRhinoObjects().Select(o => o.Geometry).OfType<AnnotationBase>().ToList();
    if (annotations.Count == 0) return;
    bool allItalic = annotations.All(annotation => annotation.IsAllItalic());
    ApplyToTextRelatedObjects(geometry => geometry is AnnotationBase,
      geometry => ((AnnotationBase)geometry).SetItalic(!allItalic));
  }

  private void ApplyTextUnderline()
  {
    if (_isUpdatingUi || _doc == null) return;
    var annotations = SelectedRhinoObjects().Select(o => o.Geometry).OfType<AnnotationBase>().ToList();
    if (annotations.Count == 0) return;
    bool allUnderlined = annotations.All(annotation => annotation.IsAllUnderlined());
    ApplyToTextRelatedObjects(geometry => geometry is AnnotationBase,
      geometry => ((AnnotationBase)geometry).SetUnderline(!allUnderlined));
  }

  private void ApplyTextContent()
  {
    if (_isUpdatingUi || _doc == null || !_textContentDirty || !_textSection.Visible) return;
    string content = _textContentArea.Text ?? "";
    if (TextContentEquivalent(content, _textContentBaseline))
    {
      _textContentDirty = false;
      return;
    }
    ApplyToTextRelatedObjects(geometry => IsTextRelatedGeometry(geometry)
        && !TextContentEquivalent(TextRelatedContent(geometry), content),
      geometry => SetTextRelatedContent(geometry, content), refresh: false);
    _textContentBaseline = content;
    _textContentMixed = false;
    _textContentDirty = false;
  }
}
