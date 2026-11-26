using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Core.Config;
using UAD.Core.Logging;
using UAD.Geometry.Features;
using UAD.Geometry.Measurements;
using UAD.Geometry.Models;
using UAD.JIS.Annotations;
using UAD.JIS.Projections;
using UAD.JIS.Standards;
using UAD.JIS.Templates;

namespace UAD.Drawing.Sheets
{
    public class DrawingSheetManager
    {
        public string Generate(object solidWorksApplication, IList<string> modelPaths, string drawingPath, int paperSize, bool exportPdf, Action<string> progress, bool useJisStandard = true, bool portrait = false, string pdfOutputDirectory = null)
        {
            if (solidWorksApplication == null) throw new ArgumentNullException(nameof(solidWorksApplication));
            if (modelPaths == null || modelPaths.Count == 0) throw new ArgumentException("Select at least one saved part.", nameof(modelPaths));
            if (string.IsNullOrWhiteSpace(drawingPath)) throw new ArgumentException("Choose an output drawing path.", nameof(drawingPath));
            if (paperSize != 6 && paperSize != 7 && paperSize != 8) throw new ArgumentOutOfRangeException(nameof(paperSize), "Use A4 landscape (6), A4 portrait (7), or A3 (8).");

            string fullDrawingPath = Path.GetFullPath(drawingPath);
            if (!string.Equals(Path.GetExtension(fullDrawingPath), ".slddrw", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a .SLDDRW filename for the drawing.", nameof(drawingPath));
            string fullPdfDirectory = string.IsNullOrWhiteSpace(pdfOutputDirectory)
                ? null
                : Path.GetFullPath(pdfOutputDirectory);
            if (modelPaths.Count == 1)
            {
                ReportProgress(progress, 0, "Preparing drawing");
                return GenerateSingle(solidWorksApplication, modelPaths[0], fullDrawingPath, paperSize,
                    exportPdf, progress, useJisStandard, portrait, fullPdfDirectory);
            }

            string directory = Path.GetDirectoryName(fullDrawingPath);
            var reports = new List<string>();
            var errors = new List<string>();
            for (int i = 0; i < modelPaths.Count; i++)
            {
                string part = modelPaths[i];
                string name = Path.GetFileNameWithoutExtension(part);
                string stem = name + "_Drawing";
                string path = Path.Combine(directory, stem + ".SLDDRW");
                string partPdfDirectory = fullPdfDirectory ?? Path.Combine(directory, "PDF");
                int suffix = 2;
                while (File.Exists(path) || (exportPdf && File.Exists(Path.Combine(partPdfDirectory,
                    Path.GetFileNameWithoutExtension(path) + ".pdf"))))
                    path = Path.Combine(directory, stem + "_" + suffix++ + ".SLDDRW");
                try
                {
                    int partIndex = i;
                    Action<string> partProgress = message => ReportPartProgress(
                        progress, partIndex, modelPaths.Count, name, message);
                    ReportProgress(progress, i * 100 / modelPaths.Count,
                        "Part " + (i + 1) + " of " + modelPaths.Count + ": " + name);
                    reports.Add(GenerateSingle(solidWorksApplication, part, path, paperSize,
                        exportPdf, partProgress, useJisStandard, portrait, fullPdfDirectory));
                }
                catch (Exception ex)
                {
                    Logger.Error("GenerateSingle failed for: " + name, ex);
                    errors.Add(name + ": " + ex.Message);
                }
            }

            string errorReport = string.Join(System.Environment.NewLine, errors);
            if (reports.Count == 0)
                throw new InvalidOperationException("No drawings were saved." + System.Environment.NewLine + errorReport);
            ReportProgress(progress, 100, "Saved " + reports.Count + " of " + modelPaths.Count + " drawings");
            string separator = System.Environment.NewLine + System.Environment.NewLine;
            string summary = "Saved " + reports.Count + " of " + modelPaths.Count + " drawings." +
                separator + string.Join(separator, reports);
            return errors.Count == 0 ? summary : summary + separator + "Drawings not saved:" +
                System.Environment.NewLine + errorReport;
        }

        private static string GenerateSingle(object solidWorksApplication, string part, string fullDrawingPath,
            int paperSize, bool exportPdf, Action<string> progress, bool useJisStandard, bool portrait,
            string pdfOutputDirectory)
        {
            string modelPath = Path.GetFullPath(part);
            var totalTimer = Stopwatch.StartNew();
            var phaseTimer = Stopwatch.StartNew();
            void LogPhase(string label)
            {
                Logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "[PERF] {0}: {1:0.00}s (total {2:0.00}s)",
                    label, phaseTimer.Elapsed.TotalSeconds, totalTimer.Elapsed.TotalSeconds));
                phaseTimer.Restart();
            }
            Logger.Info("GenerateSingle START — model: " + modelPath);
            if (!File.Exists(modelPath)) throw new FileNotFoundException("Part file not found.", modelPath);
            string outputDirectory = Path.GetDirectoryName(fullDrawingPath);
            if (!Directory.Exists(outputDirectory)) Directory.CreateDirectory(outputDirectory);
            // Keep the specialized legacy C10 sheet available when explicitly
            // selecting A4 portrait. The application default is A3 landscape.
            bool c10Reference = useJisStandard && paperSize == 7 && portrait &&
                IsC10ReferencePart(modelPath);
            double width = paperSize == 8 ? 0.420 : (paperSize == 7 || portrait ? 0.210 : 0.297);
            double height = paperSize == 8 ? 0.297 : (paperSize == 7 || portrait ? 0.297 : 0.210);

            ISldWorks app = solidWorksApplication as ISldWorks;
            if (app == null) throw new InvalidOperationException("The connected object is not a SolidWorks application.");
            HashSet<string> openDrawingsBefore = GetOpenDrawingKeys(app);
            HashSet<string> openPartsBefore = GetOpenPartKeys(app);
            bool useProvidedA3Template = paperSize == 8 && !portrait;
            string template = useProvidedA3Template
                ? ResolveA3TemplatePath(app, paperSize, width, height)
                : app.GetDocumentTemplate(3, "", paperSize, width, height);
            if (string.IsNullOrWhiteSpace(template) || !File.Exists(template))
            {
                string message = useProvidedA3Template
                    ? "Could not find an A3 drawing template (checked Registry 'A3TemplatePath', application folder 'BAN VE MAU\\A3 MAU.DRWDOT', legacy path, and SolidWorks default template)."
                    : "SolidWorks did not return a valid default drawing template. Set a default drawing template in SolidWorks Options.";
                throw new InvalidOperationException(message);
            }
            bool prevCommandInProgress = false;
            try { prevCommandInProgress = app.CommandInProgress; app.CommandInProgress = true; } catch { }
            ModelDoc2 drawingModel = null;
            ModelView activeModelView = null;
            FeatureManager featureMgr = null;
            bool prevGraphicsUpdate = true;
            bool prevFeatureTree = true;
            bool prevFeatureTreeWindow = true;
            var failures = new List<string>();
            string pdfPath = null;
            try
            {
                drawingModel = app.NewDocument(template, paperSize, width, height) as ModelDoc2;
                if (drawingModel == null) throw new InvalidOperationException("SolidWorks could not create a drawing document.");
                DrawingDoc drawing = drawingModel as DrawingDoc;
                if (drawing == null) throw new InvalidOperationException("The new SolidWorks document is not a drawing.");
                try
                {
                    featureMgr = drawingModel.FeatureManager;
                    if (featureMgr != null)
                    {
                        prevFeatureTree = featureMgr.EnableFeatureTree;
                        prevFeatureTreeWindow = featureMgr.EnableFeatureTreeWindow;
                        featureMgr.EnableFeatureTree = false;
                        featureMgr.EnableFeatureTreeWindow = false;
                    }
                    activeModelView = drawingModel.ActiveView as ModelView;
                    if (activeModelView != null)
                    {
                        prevGraphicsUpdate = activeModelView.EnableGraphicsUpdate;
                        activeModelView.EnableGraphicsUpdate = false;
                    }
                }
                catch { }
                ReportProgress(progress, 5, "Drawing sheet created");
                ApplyJisDocumentProperties(drawingModel, failures);
                LogPhase("NewDocument + JIS properties");
                ReportProgress(progress, 10, "Loading model and template");
                ModelDoc2 sourceModel = IsStepPath(modelPath)
                    ? ImportStepPart(app, modelPath, outputDirectory)
                    : EnsurePartIsOpen(app, modelPath);
                if (IsStepPath(modelPath)) modelPath = sourceModel.GetPathName();
                LogPhase("Import/Open source part");
                bool suppressPocketPlatePositions = false;
                ActivateDrawing(app, drawingModel);
                GeometryInfo geometry = null;
                // Declared here so it stays in scope outside the else-block (used below).
                CylinderInfo turningAxis = null;
                if (c10Reference)
                {
                    ArrangeC10Views(drawing, modelPath);
                }
                else
                {
                    ReportProgress(progress, 16, "Analyzing bounding box");
                    geometry = new BoundingBoxCalculator().Calculate(sourceModel);
                    LogPhase("BoundingBoxCalculator");
                    ReportProgress(progress, 19, "Analyzing holes");
                    new HoleAnalyzer().Analyze(sourceModel, geometry);
                    LogPhase("HoleAnalyzer (" + geometry.Holes.Count + " holes, " + geometry.Cylinders.Count + " cyls)");
                    ReportProgress(progress, 23, "Analyzing slots");
                    new SlotAnalyzer().Analyze(sourceModel, geometry);
                    LogPhase("SlotAnalyzer (" + geometry.Slots.Count + " slots)");
                    ReportProgress(progress, 26, "Analyzing chamfers");
                    new ChamferAnalyzer().Analyze(sourceModel, geometry);
                    LogPhase("ChamferAnalyzer (" + geometry.Chamfers.Count + " chamfers)");
                    ReportProgress(progress, 29, "Analyzing fillets");
                    new FilletAnalyzer().Analyze(sourceModel, geometry);
                    LogPhase("FilletAnalyzer (" + geometry.Fillets.Count + " fillets)");
                    // Cache result — FindTurningAxis runs LINQ O(n²) on cylinders;
                    // must NOT be called again anywhere in this pipeline.
                    turningAxis = FindTurningAxis(geometry);
                    if (turningAxis != null)
                    {
                        if (!useJisStandard)
                        {
                            useJisStandard = true;
                            ApplyJisDocumentProperties(drawingModel, failures);
                        }
                        var properties = (drawing.GetCurrentSheet() as Sheet)?.GetProperties2() as Array;
                        if (properties == null || properties.Length < 5 ||
                            Convert.ToBoolean(properties.GetValue(4), CultureInfo.InvariantCulture))
                            throw new InvalidOperationException("The turning drawing requires JIS third-angle projection.");
                    }
                    suppressPocketPlatePositions = turningAxis == null && geometry.Holes.Count(hole => hole != null) >= 30;
                    ReportProgress(progress, 32, "Choosing views and dimension datum");
                    View mainOrthoView = null;
                    double orthographicScale = CreateDynamicOrthographicViews(drawing, drawingModel, modelPath,
                        geometry, turningAxis, useProvidedA3Template, failures, out mainOrthoView);

                    if (!useProvidedA3Template) drawingModel.EditRebuild3();
                    try
                    {
                        // Keep the isometric view in the lower-left free zone;
                        // the A3 JIS title block starts at x=154 mm and y=10 mm.
                        View isometric = drawing.CreateDrawViewFromModelView3(modelPath, "*Isometric", 0.075, 0.085, 0) as View;
                        if (isometric == null)
                            failures.Add(Path.GetFileName(modelPath) + ": SolidWorks could not create the isometric view.");
                        else
                        {
                            isometric.UseSheetScale = 0;
                            isometric.UseParentScale = false;
                            if (useProvidedA3Template)
                            {
                                double fitScale = ScaleForViewBox(isometric, 0.092, 0.062);
                                isometric.ScaleDecimal = Math.Min(fitScale, orthographicScale * 0.70);
                                // Batch: set scale AND place view first, then one single rebuild.
                                PlaceViewAt(isometric, 0.075, 0.065);
                                drawingModel.EditRebuild3();
                                RequireViewInBox(isometric, 0.075, 0.065, 0.100, 0.070);
                            }
                            else isometric.ScaleDecimal = 1.50;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (useProvidedA3Template) throw;
                        failures.Add(Path.GetFileName(modelPath) + ": isometric view skipped (" + ex.Message + ").");
                    }
                }
                if (!c10Reference) VerifyProjectedViewLayout(drawing);
                SetOrthographicViewsToHiddenLineRemoved(drawing, drawingModel, geometry, failures, modelPath);
                LogPhase("Create + layout views");
                ReportProgress(progress, 60, "Projected views created");
                ReportProgress(progress, 66, "Adding dimensions and hole notes");
                if (c10Reference)
                    CreateC10ReferenceDetails(app, drawing, drawingModel, modelPath, failures);
                else
                    CreateReferenceSheetDetails(app, drawing, drawingModel, sourceModel, geometry, modelPath,
                        ((Sheet)drawing.GetCurrentSheet()).GetName(), width, height, failures, useJisStandard,
                        suppressPocketPlatePositions, progress, turningAxis);
                drawingModel.EditRebuild3();
                LogPhase("Sheet details + rebuild");

                ActivateDrawing(app, drawingModel);
                drawingModel.SetPickMode();
                drawingModel.ClearSelection2(true);
                drawing.EditSheet();
                if (geometry != null && turningAxis is CylinderInfo axisForCenterline)
                {
                    AddTurningCenterlines(app, drawing, drawingModel, geometry, axisForCenterline, failures);
                    drawingModel.EditRebuild3();
                }
                for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                    view != null; view = view.GetNextView() as View)
                {
                    if (IsDimensionView(view) && drawing.ActivateView(view.GetName2()))
                        RemoveDuplicateOrdinateDimensions(drawingModel, view, failures);
                }
                drawing.EditSheet();
                if (!c10Reference)
                {
                    PruneEmptyOrthographicViews(drawing, drawingModel,
                        FindMainDrawingView(drawing, geometry, turningAxis),
                        useProvidedA3Template, turningAxis != null, failures);
                }
                LogPhase("Centerlines + duplicate cleanup + prune empty views");

                // Restore UI/Graphics before saving & PDF export so drawing thumbnails and PDF render cleanly.
                if (activeModelView != null) { try { activeModelView.EnableGraphicsUpdate = prevGraphicsUpdate; } catch { } activeModelView = null; }
                if (featureMgr != null)
                {
                    try { featureMgr.EnableFeatureTree = prevFeatureTree; } catch { }
                    try { featureMgr.EnableFeatureTreeWindow = prevFeatureTreeWindow; } catch { }
                    featureMgr = null;
                }
                try { drawingModel.GraphicsRedraw2(); } catch { }

                ReportProgress(progress, 88, "Saving drawing file");
                fullDrawingPath = SaveDrawing(app, drawingModel, fullDrawingPath, failures);
                if (exportPdf)
                {
                    ReportProgress(progress, 94, "Exporting PDF");
                    string pdfDirectory = string.IsNullOrWhiteSpace(pdfOutputDirectory)
                        ? Path.Combine(outputDirectory, "PDF")
                        : Path.GetFullPath(pdfOutputDirectory);
                    Directory.CreateDirectory(pdfDirectory);
                    pdfPath = Path.Combine(pdfDirectory, Path.GetFileNameWithoutExtension(fullDrawingPath) + ".pdf");
                    int pdfErrors = 0;
                    int pdfWarnings = 0;
                    object pdfData = app.GetExportFileData(1);
                    bool pdfSaved = drawingModel.Extension.SaveAs3(pdfPath, 0, 1, pdfData, null, ref pdfErrors, ref pdfWarnings);
                    if (!pdfSaved || pdfErrors != 0) failures.Add("PDF export failed (SolidWorks error " + pdfErrors + ").");
                }
                LogPhase("Save drawing + PDF");
                ReportProgress(progress, 98, "Closing generated drawing documents");
                CloseGeneratedDrawings(app, openDrawingsBefore, failures);
                CloseDesignedPart(app, modelPath, openPartsBefore, failures);
                LogPhase("Close generated documents");
            }
            finally
            {
                if (activeModelView != null) { try { activeModelView.EnableGraphicsUpdate = prevGraphicsUpdate; } catch { } }
                if (featureMgr != null)
                {
                    try { featureMgr.EnableFeatureTree = prevFeatureTree; } catch { }
                    try { featureMgr.EnableFeatureTreeWindow = prevFeatureTreeWindow; } catch { }
                }
                try { app.CommandInProgress = prevCommandInProgress; } catch { }
            }
            string result = "Drawing: " + fullDrawingPath;
            if (pdfPath != null && File.Exists(pdfPath)) result += System.Environment.NewLine + "PDF: " + pdfPath;
            if (failures.Count > 0)
            {
                result += System.Environment.NewLine + System.Environment.NewLine + "Items needing attention:" + System.Environment.NewLine + "- " + string.Join(System.Environment.NewLine + "- ", failures.ToArray());
                foreach (var f in failures) Logger.Warning("GenerateSingle warning: " + f);
            }
            ReportProgress(progress, 100, "Finished");
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "GenerateSingle END ({0:0.00}s) — output: {1}",
                totalTimer.Elapsed.TotalSeconds, fullDrawingPath));
            return result;
        }

        private static string ResolveA3TemplatePath(ISldWorks app, int paperSize, double width, double height)
        {
            try
            {
                using (var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\UniversalAutoDrawing\Output"))
                {
                    string configured = settings?.GetValue("A3TemplatePath") as string;
                    if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                        return configured;
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }

            string bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BAN VE MAU", "A3 MAU.DRWDOT");
            if (File.Exists(bundled)) return bundled;

            const string legacyPath = @"D:\Solidwork2026\BAN VE MAU\A3 MAU.DRWDOT";
            if (File.Exists(legacyPath)) return legacyPath;

            return app.GetDocumentTemplate(3, "", paperSize, width, height);
        }

        private static void ReportProgress(Action<string> progress, int percent, string message)
        {
            if (progress == null) return;
            percent = Math.Max(0, Math.Min(100, percent));
            progress(percent.ToString(CultureInfo.InvariantCulture) + "% " + message);
        }

        private static void ReportPartProgress(Action<string> progress, int partIndex, int partCount,
            string partName, string localMessage)
        {
            if (progress == null) return;
            int localPercent = 0;
            string detail = localMessage ?? string.Empty;
            int marker = detail.IndexOf('%');
            int parsed;
            if (marker > 0 && int.TryParse(detail.Substring(0, marker), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out parsed))
            {
                localPercent = Math.Max(0, Math.Min(100, parsed));
                detail = detail.Substring(marker + 1).TrimStart();
            }
            int totalPercent = (partIndex * 100 + localPercent) / Math.Max(1, partCount);
            ReportProgress(progress, totalPercent,
                "Part " + (partIndex + 1) + " of " + partCount + " - " + partName + ": " + detail);
        }

        private static HashSet<string> GetOpenDrawingKeys(ISldWorks app)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Array documents = app.GetDocuments() as Array;
            if (documents == null) return keys;
            foreach (object item in documents)
            {
                ModelDoc2 document = item as ModelDoc2;
                if (document == null || document.GetType() != (int)swDocumentTypes_e.swDocDRAWING) continue;
                string path = document.GetPathName();
                string key = string.IsNullOrWhiteSpace(path)
                    ? "TITLE:" + document.GetTitle()
                    : "PATH:" + Path.GetFullPath(path);
                keys.Add(key);
            }
            return keys;
        }

        private static void CloseGeneratedDrawings(ISldWorks app, HashSet<string> openBefore,
            List<string> failures)
        {
            Array documents = app.GetDocuments() as Array;
            if (documents == null) return;
            var generated = new List<Tuple<string, string>>();
            foreach (object item in documents)
            {
                ModelDoc2 document = item as ModelDoc2;
                if (document == null || document.GetType() != (int)swDocumentTypes_e.swDocDRAWING) continue;
                string path = document.GetPathName();
                string title = document.GetTitle();
                string key = string.IsNullOrWhiteSpace(path) ? "TITLE:" + title : "PATH:" + Path.GetFullPath(path);
                if (!openBefore.Contains(key)) generated.Add(Tuple.Create(title, path));
            }

            foreach (Tuple<string, string> item in generated)
            {
                try
                {
                    app.CloseDoc(item.Item1);
                    if (!string.IsNullOrWhiteSpace(item.Item2) && app.GetOpenDocumentByName(item.Item2) != null)
                        failures.Add("The drawing was saved but could not be closed in SolidWorks: " + item.Item2);
                }
                catch (Exception ex)
                {
                    failures.Add("A drawing created for this run could not be closed in SolidWorks: " + ex.Message);
                }
            }

            foreach (string key in GetOpenDrawingKeys(app))
                if (!openBefore.Contains(key))
                    failures.Add("A drawing opened for this run is still open in SolidWorks: " + key);
        }

        private static HashSet<string> GetOpenPartKeys(ISldWorks app)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Array documents = app.GetDocuments() as Array;
            if (documents == null) return keys;
            foreach (object item in documents)
            {
                ModelDoc2 document = item as ModelDoc2;
                if (document == null || document.GetType() != (int)swDocumentTypes_e.swDocPART) continue;
                string path = document.GetPathName();
                if (!string.IsNullOrWhiteSpace(path)) keys.Add(Path.GetFullPath(path));
            }
            return keys;
        }

        private static void CloseDesignedPart(ISldWorks app, string modelPath,
            HashSet<string> openPartsBefore, List<string> failures)
        {
            // Never close a part that the user already had open before running UAD.
            if (openPartsBefore != null && !string.IsNullOrWhiteSpace(modelPath) &&
                openPartsBefore.Contains(Path.GetFullPath(modelPath))) return;
            ModelDoc2 part = app.GetOpenDocumentByName(modelPath) as ModelDoc2;
            if (part == null || part.GetType() != (int)swDocumentTypes_e.swDocPART) return;
            if (part.GetSaveFlag())
            {
                failures.Add("The generated drawing was saved, but the source part has unsaved changes and remains open: " + modelPath);
                return;
            }

            try
            {
                string title = part.GetTitle();
                app.CloseDoc(title);
                if (app.GetOpenDocumentByName(modelPath) != null)
                    failures.Add("The generated drawing was saved, but the source part could not be closed: " + modelPath);
            }
            catch (Exception ex)
            {
                failures.Add("The generated drawing was saved, but the source part could not be closed: " + ex.Message);
            }
        }

        private static void ActivateDrawing(ISldWorks app, ModelDoc2 drawingModel)
        {
            if (object.Equals(app.ActiveDoc, drawingModel)) return;
            int activationError = 0;
            object active = app.ActivateDoc3(drawingModel.GetTitle(), false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationError);
            if (!object.Equals(active, drawingModel) && !object.Equals(app.ActiveDoc, drawingModel))
                throw new InvalidOperationException("Could not activate the generated drawing (SolidWorks error " +
                    activationError + ").");
        }

        private static string SaveDrawing(ISldWorks app, ModelDoc2 drawingModel, string requestedPath,
            List<string> messages)
        {
            string path = requestedPath;
            int errors = 0;
            int warnings = 0;
            bool destinationOpen = app.GetOpenDocumentByName(requestedPath) != null;
            bool saved = !destinationOpen && drawingModel.Extension.SaveAs3(path,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, null, ref errors, ref warnings);

            const swFileSaveError_e existingFileErrors = swFileSaveError_e.swFileLockError |
                swFileSaveError_e.swReadOnlySaveError | swFileSaveError_e.swFileSaveAsDoNotOverwrite;
            bool existingFileBlocked = !saved && File.Exists(requestedPath) &&
                ((swFileSaveError_e)errors & existingFileErrors) != 0;
            if (destinationOpen || existingFileBlocked)
            {
                string stem = Path.GetFileNameWithoutExtension(requestedPath);
                string folder = Path.GetDirectoryName(requestedPath);
                int suffix = 2;
                do
                {
                    path = Path.Combine(folder, stem + "_" + suffix++ + ".SLDDRW");
                }
                while (File.Exists(path) || app.GetOpenDocumentByName(path) != null);

                errors = 0;
                warnings = 0;
                saved = drawingModel.Extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
                if (saved && errors == 0)
                    messages.Add("The requested file was open or blocked by SolidWorks. Saved under a new name: " + path);
            }

            if (!saved || errors != 0 || !File.Exists(path))
                throw new InvalidOperationException("Drawing save failed: " + path + System.Environment.NewLine +
                    "SolidWorks error " + errors + " (" + (swFileSaveError_e)errors +
                    "), warning " + warnings + ". The generated drawing is still open in SolidWorks.");
            return path;
        }

        private static double RepositionOrthographicViews(DrawingDoc drawing, ModelDoc2 drawingModel,
            GeometryInfo geometry, List<string> failures, string modelPath, bool a3,
            CylinderInfo cachedTurningAxis = null)
        {
            try
            {
                var items = new List<Tuple<View, double, double, double, double, double, double>>();
                View view = drawing.GetFirstView() as View;
                while (view != null)
                {
                    string name = view.GetName2();
                    if (!string.IsNullOrEmpty(name) && name.StartsWith("Drawing View", StringComparison.Ordinal))
                    {
                        Array outline = view.GetOutline() as Array;
                        if (outline != null && outline.Length >= 4)
                        {
                            double x0 = Convert.ToDouble(outline.GetValue(0), CultureInfo.InvariantCulture);
                            double y0 = Convert.ToDouble(outline.GetValue(1), CultureInfo.InvariantCulture);
                            double x1 = Convert.ToDouble(outline.GetValue(2), CultureInfo.InvariantCulture);
                            double y1 = Convert.ToDouble(outline.GetValue(3), CultureInfo.InvariantCulture);
                            if (x1 > x0 && y1 > y0)
                                items.Add(Tuple.Create(view, x0, y0, x1, y1, (x0 + x1) / 2.0, (y0 + y1) / 2.0));
                        }
                    }
                    view = view.GetNextView() as View;
                }
                if (items.Count == 0) throw new InvalidOperationException("SolidWorks returned no orthographic view outlines.");

                // Use the cached turning axis — avoids repeated O(n²) LINQ scan.
                CylinderInfo turning = cachedTurningAxis;
                int turningAxis = turning == null ? -1 : TurningAxisIndex(turning);
                var main = turning == null ? null : items
                    .Where(item => item.Item1.GetBaseView() == null && GetProjectedAxis(item.Item1.ModelToViewTransform?.ArrayData as double[], 0) == turningAxis)
                    .OrderByDescending(item => (item.Item4 - item.Item2) * (item.Item5 - item.Item3))
                    .FirstOrDefault();
                if (main == null && turning != null)
                    main = items.Where(item => GetProjectedAxis(item.Item1.ModelToViewTransform?.ArrayData as double[], 1) == turningAxis)
                        .OrderByDescending(item => (item.Item4 - item.Item2) * (item.Item5 - item.Item3))
                        .FirstOrDefault();
                if (main == null)
                    main = items.Where(item => item.Item1.GetBaseView() == null)
                        .OrderByDescending(item => (item.Item4 - item.Item2) * (item.Item5 - item.Item3))
                        .FirstOrDefault();
                if (main == null)
                    main = items.OrderByDescending(item => (item.Item4 - item.Item2) * (item.Item5 - item.Item3)).First();
                var others = items.Where(v => !object.ReferenceEquals(v.Item1, main.Item1)).ToList();

                // Keep the long axis of an axial cylindrical part horizontal on the drawing sheet.
                if (turning != null && GetProjectedAxis(main.Item1.ModelToViewTransform?.ArrayData as double[], 1) == turningAxis)
                {
                    main.Item1.Angle = main.Item1.Angle + Math.PI / 2.0;
                    drawingModel.EditRebuild3();
                }
                double[] mainTransform = main.Item1.ModelToViewTransform?.ArrayData as double[];
                var projected = others.Select(item => Tuple.Create(item,
                    JISProjectionRules.GetThirdAngleSide(mainTransform,
                        item.Item1.ModelToViewTransform?.ArrayData as double[]))).ToList();
                var upper = projected.FirstOrDefault(item => item.Item2 == JISProjectionSide.Above ||
                    item.Item2 == JISProjectionSide.Below);
                var side = projected.FirstOrDefault(item => item.Item2 == JISProjectionSide.Left ||
                    item.Item2 == JISProjectionSide.Right);
                if (upper != null) others.Remove(upper.Item1);
                if (side != null) others.Remove(side.Item1);
                if (others.Count > 0)
                    failures.Add(Path.GetFileName(modelPath) + ": one or more non-orthogonal views could not be positioned as JIS third-angle projections.");

                // Keep SolidWorks' view relationship anchored to the selected
                // principal view. The side and end views must remain true JIS
                // third-angle projections of this view after layout changes.
                if (turning == null && upper != null && !upper.Item1.Item1.AlignWithView(
                    (int)swAlignViewTypes_e.swAlignViewVerticalCenter, main.Item1))
                    failures.Add(Path.GetFileName(modelPath) + ": SolidWorks could not align the upper/lower projection to the principal view.");
                if (turning == null && side != null && !side.Item1.Item1.AlignWithView(
                    (int)swAlignViewTypes_e.swAlignViewHorizontalCenter, main.Item1))
                    failures.Add(Path.GetFileName(modelPath) + ": SolidWorks could not align the side projection to the principal view.");

                double scale = ScaleForViewBox(main.Item1, a3 ? 0.152 : 0.112, a3 ? 0.124 : 0.082);
                if (upper != null) scale = Math.Min(scale, ScaleForViewBox(upper.Item1.Item1,
                    a3 ? 0.152 : 0.112, a3 ? 0.064 : 0.045));
                if (side != null) scale = Math.Min(scale, ScaleForViewBox(side.Item1.Item1,
                    a3 ? 0.140 : 0.092, a3 ? 0.124 : 0.082));
                const double a3Bottom = 0.108, a3Top = 0.280, a3RowGap = 0.033;
                if (a3 && upper != null)
                {
                    double lowerHeight = UnscaledViewHeight(main.Item1);
                    if (side != null) lowerHeight = Math.Max(lowerHeight, UnscaledViewHeight(side.Item1.Item1));
                    double upperHeight = UnscaledViewHeight(upper.Item1.Item1);
                    scale = Math.Min(scale, (a3Top - a3Bottom - a3RowGap) / (lowerHeight + upperHeight));
                }
                main.Item1.UseSheetScale = 0;
                main.Item1.ScaleDecimal = scale;
                if (turning == null && upper != null)
                {
                    upper.Item1.Item1.UseSheetScale = 0;
                    upper.Item1.Item1.UseParentScale = false;
                    upper.Item1.Item1.ScaleDecimal = scale;
                }
                if (turning == null && side != null)
                {
                    side.Item1.Item1.UseSheetScale = 0;
                    side.Item1.Item1.UseParentScale = false;
                    side.Item1.Item1.ScaleDecimal = scale;
                }
                double frontX = a3 ? 0.110 : 0.142;
                double frontY = a3 ? 0.155 : 0.166;
                double sideX = a3 ? 0.296 : 0.278;
                double lowerHalfHeight = 0, upperHalfHeight = 0;
                if (a3)
                {
                    drawingModel.EditRebuild3();
                    lowerHalfHeight = ViewHeight(main.Item1) / 2.0;
                    if (side != null) lowerHalfHeight = Math.Max(lowerHalfHeight, ViewHeight(side.Item1.Item1) / 2.0);
                    if (upper != null) upperHalfHeight = ViewHeight(upper.Item1.Item1) / 2.0;
                    if (upper != null)
                    {
                        // Center the pair inside the usable A3 view band. For a
                        // below/left view the same rule applies, with its sign taken
                        // from the projected camera direction.
                        double pairMidY = (a3Bottom + a3Top) / 2.0;
                        double verticalSign = upper.Item2 == JISProjectionSide.Above ? 1.0 : -1.0;
                        frontY = pairMidY - verticalSign * (upperHalfHeight + a3RowGap / 2.0);
                    }
                }
                if (side != null && side.Item2 == JISProjectionSide.Left)
                {
                    double swap = frontX;
                    frontX = sideX;
                    sideX = swap;
                }
                PlaceViewAt(main.Item1, frontX, frontY);
                if (upper != null)
                {
                    double verticalSign = upper.Item2 == JISProjectionSide.Above ? 1.0 : -1.0;
                    PlaceViewAt(upper.Item1.Item1, frontX,
                        frontY + verticalSign * (lowerHalfHeight + a3RowGap + upperHalfHeight));
                }
                if (side != null) PlaceViewAt(side.Item1.Item1, sideX, frontY);
                for (int i = 0; i < others.Count; i++)
                    PlaceViewAt(others[i].Item1, 0.278, 0.166 - (i + 1) * 0.075);
                if (a3)
                {
                    drawingModel.EditRebuild3();
                    RequireViewInBox(main.Item1, frontX, frontY, 0.168, lowerHalfHeight * 2 + 0.004);
                    if (upper != null)
                    {
                        double verticalSign = upper.Item2 == JISProjectionSide.Above ? 1.0 : -1.0;
                        double projectedY = frontY + verticalSign * (lowerHalfHeight + a3RowGap + upperHalfHeight);
                        RequireViewInBox(upper.Item1.Item1, frontX, projectedY, 0.168, upperHalfHeight * 2 + 0.004);
                    }
                    if (side != null) RequireViewInBox(side.Item1.Item1, sideX, frontY, 0.156, lowerHalfHeight * 2 + 0.004);
                }
                return scale;
            }
            catch (Exception ex)
            {
                if (a3) throw;
                failures.Add(Path.GetFileName(modelPath) + ": could not arrange projected views (" + ex.Message + ").");
                return 1.0;
            }
        }

        private static void AddTurningCenterlines(ISldWorks app, DrawingDoc drawing, ModelDoc2 model,
            GeometryInfo geometry, CylinderInfo axis, List<string> failures)
        {
            for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                view != null; view = view.GetNextView() as View)
            {
                if (!IsDimensionView(view)) continue;
                if (GetProjectedAxis(view.ModelToViewTransform?.ArrayData as double[], 0) != TurningAxisIndex(axis))
                    continue;
                AddTurningCenterline(app, drawing, model, geometry, axis, failures, view);
            }
        }

        private static void AddTurningCenterline(ISldWorks app, DrawingDoc drawing, ModelDoc2 model,
            GeometryInfo geometry, CylinderInfo axis, List<string> failures, View view)
        {
            if (view == null || !drawing.ActivateView(view.GetName2())) return;
            try
            {
                int index = TurningAxisIndex(axis);
                var transform = view.ModelToViewTransform;
                if (GetProjectedAxis(transform?.ArrayData as double[], 0) != index) return;
                var math = app.GetMathUtility() as MathUtility;
                var start = new[] { axis.OriginX / 1000, axis.OriginY / 1000, axis.OriginZ / 1000 };
                var end = (double[])start.Clone();
                start[index] = new[] { geometry.MinX, geometry.MinY, geometry.MinZ }[index] / 1000;
                end[index] = new[] { geometry.MaxX, geometry.MaxY, geometry.MaxZ }[index] / 1000;
                var left = ToSheetCoordinates(math, transform, start);
                var right = ToSheetCoordinates(math, transform, end);
                var sketch = view.GetSketch() as Sketch;
                var sheetToSketch = sketch?.ModelToSketchTransform;
                if (left == null || right == null || sheetToSketch == null) return;
                if (left[0] > right[0]) { var swap = left; left = right; right = swap; }
                var a = ToSheetCoordinates(math, sheetToSketch, new[] { left[0] - 0.003, left[1], 0.0 });
                var b = ToSheetCoordinates(math, sheetToSketch, new[] { right[0] + 0.003, right[1], 0.0 });
                if (a == null || b == null) return;
                model.ClearSelection2(true);
                var manager = model.SketchManager;
                bool previous = manager.AddToDB;
                try
                {
                    manager.AddToDB = true;
                    if (manager.CreateCenterLine(a[0], a[1], 0, b[0], b[1], 0) == null)
                        failures.Add(view.GetName2() + ": SolidWorks could not create the turning centerline.");
                }
                finally { manager.AddToDB = previous; }
            }
            catch (Exception ex) { failures.Add("Turning centerline: " + ex.Message); }
            finally { drawing.ActivateView(""); }
        }

        private static void CreateTurningViews(DrawingDoc drawing, ModelDoc2 model,
            string modelPath, CylinderInfo axis, GeometryInfo geometry)
        {
            int axialIndex = TurningAxisIndex(axis);
            string[] positiveViews = { "*Right", "*Top", "*Front" };
            string[] negativeViews = { "*Left", "*Bottom", "*Back" };
            int fallbackAxis = axialIndex == 2 ? 0 : 2;
            int[] radialAxes = Enumerable.Range(0, 3).Where(index => index != axialIndex).ToArray();
            int depth = ChoosePrincipalViewingAxis(geometry,
                new[] { geometry.LengthX, geometry.WidthY, geometry.HeightZ }, axialIndex, fallbackAxis);
            int otherDepth = radialAxes.First(index => index != depth);
            int sign = PreferredBlindHoleOpeningSign(geometry, depth, 1);
            string orientation = (sign > 0 ? positiveViews : negativeViews)[depth];
            const double x = 0.110, y = 0.155;
            View main = drawing.CreateDrawViewFromModelView3(modelPath, orientation, x, y, 0);
            if (main == null) throw new InvalidOperationException("Could not create the turning base view.");
            model.EditRebuild3();
            if (GetProjectedAxis(main.ModelToViewTransform?.ArrayData as double[], 1) == axialIndex)
            {
                main.Angle += Math.PI / 2;
                model.EditRebuild3();
            }
            if (GetProjectedAxis(main.ModelToViewTransform?.ArrayData as double[], 0) != axialIndex)
                throw new InvalidOperationException("The turning axis is not horizontal in the base view.");

            View Project(double targetX, double targetY)
            {
                model.ClearSelection2(true);
                if (!model.Extension.SelectByID2(main.GetName2(), "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0))
                    throw new InvalidOperationException("Could not select the turning base view.");
                View child = drawing.CreateUnfoldedViewAt3(targetX, targetY, 0, false);
                if ((child?.GetBaseView() as View)?.GetName2() != main.GetName2())
                    throw new InvalidOperationException("The projected view has no direct link to the turning base view.");
                return child;
            }

            var transform = (double[])main.ModelToViewTransform.ArrayData;
            int upSign = Math.Sign(transform[otherDepth * 3 + 1]);
            int rightSign = Math.Sign(transform[axialIndex * 3]);
            int radialSign = PreferredBlindHoleOpeningSign(geometry, otherDepth, upSign);
            int axialSign = PreferredBlindHoleOpeningSign(geometry, axialIndex, rightSign);
            View upper = Project(x, radialSign == upSign ? 0.245 : 0.065);
            View end = Project(axialSign == rightSign ? 0.296 : 0.035, y);
            if (!main.SetName2("Drawing View Base") || !upper.SetName2("Drawing View1") ||
                !end.SetName2("Drawing View2") || !main.SetName2("Drawing View3"))
                throw new InvalidOperationException("Could not assign turning view names.");
            model.ClearSelection2(true);
            model.EditRebuild3();
        }

        private static int ChoosePrincipalViewingAxis(GeometryInfo geometry, double[] extents,
            int excludedAxis = -1, int preferredAxis = -1)
        {
            int bestAxis = -1, bestCoverage = -1, bestFamilies = -1;
            double bestArea = -1;
            double[] min = { geometry.MinX, geometry.MinY, geometry.MinZ };
            double[] max = { geometry.MaxX, geometry.MaxY, geometry.MaxZ };
            for (int axis = 0; axis < 3; axis++)
            {
                if (axis == excludedAxis) continue;
                int holesOnEitherSide = 0, holesAtMin = 0, holesAtMax = 0;
                var families = new HashSet<string>(StringComparer.Ordinal);
                foreach (HoleInfo hole in geometry.Holes)
                {
                    if (hole == null || !hole.HasCenterLocation ||
                        Math.Abs(axis == 0 ? hole.AxisDirectionX : axis == 1 ? hole.AxisDirectionY : hole.AxisDirectionZ) < 0.999)
                        continue;
                    families.Add(HoleCalloutKey(hole));
                    var circle = hole.IsBlind ? ((hole.TargetEdge as Edge)?.GetCurve() as Curve)?.CircleParams as double[] : null;
                    double opening = circle != null && circle.Length >= 3 ? circle[axis] * 1000 : double.NaN;
                    double tolerance = Math.Max(0.25, extents[axis] * 0.0005);
                    if (Math.Abs(opening - min[axis]) <= tolerance) holesAtMin++;
                    else if (Math.Abs(opening - max[axis]) <= tolerance) holesAtMax++;
                    else holesOnEitherSide++;
                }
                int slots = geometry.Slots.Count(slot => slot != null &&
                    Math.Abs(axis == 0 ? slot.AxisDirectionX : axis == 1 ? slot.AxisDirectionY : slot.AxisDirectionZ) >= 0.999);
                int coverage = holesOnEitherSide + Math.Max(holesAtMin, holesAtMax) + slots;
                int familyCount = families.Count + (slots > 0 ? 1 : 0);
                double area = extents[(axis + 1) % 3] * extents[(axis + 2) % 3];
                if (coverage < bestCoverage ||
                    (coverage == bestCoverage && familyCount < bestFamilies) ||
                    (coverage == bestCoverage && familyCount == bestFamilies &&
                        (area < bestArea || (area == bestArea && axis != preferredAxis)))) continue;
                bestCoverage = coverage;
                bestFamilies = familyCount;
                bestArea = area;
                bestAxis = axis;
            }
            return bestAxis;
        }

        private static void CreatePrincipalAxisViews(DrawingDoc drawing, ModelDoc2 drawingModel,
            string modelPath, GeometryInfo geometry)
        {
            double[] extents = { geometry.LengthX, geometry.WidthY, geometry.HeightZ };
            int viewDepthAxis = ChoosePrincipalViewingAxis(geometry, extents);
            string[] positiveViews = { "*Right", "*Top", "*Front" };
            string[] negativeViews = { "*Left", "*Bottom", "*Back" };
            int openingSign = PreferredBlindHoleOpeningSign(geometry, viewDepthAxis, 1);
            string orientation = (openingSign > 0 ? positiveViews : negativeViews)[viewDepthAxis];
            View main = drawing.CreateDrawViewFromModelView3(modelPath, orientation, 0.110, 0.155, 0) as View;
            if (main == null)
                throw new InvalidOperationException("SolidWorks could not create the principal orthographic view.");

            drawingModel.EditRebuild3();
            View Project(double x, double y)
            {
                drawingModel.ClearSelection2(true);
                if (!drawingModel.Extension.SelectByID2(main.GetName2(), "DRAWINGVIEW",
                    0, 0, 0, false, 0, null, 0))
                    throw new InvalidOperationException("SolidWorks could not select the principal view for projection.");
                View projected = drawing.CreateUnfoldedViewAt3(x, y, 0, false) as View;
                if (projected == null || !object.Equals(projected.GetBaseView(), main))
                    throw new InvalidOperationException("SolidWorks could not create a projected view linked to the principal view.");
                return projected;
            }

            var transform = main.ModelToViewTransform?.ArrayData as double[];
            int upAxis = GetProjectedAxis(transform, 1);
            int sideAxis = GetProjectedAxis(transform, 0);
            int upSign = upAxis < 0 ? 1 : Math.Sign(transform[upAxis * 3 + 1]);
            int rightSign = sideAxis < 0 ? 1 : Math.Sign(transform[sideAxis * 3]);
            bool fromAbove = upAxis < 0 || PreferredBlindHoleOpeningSign(geometry, upAxis, upSign) == upSign;
            bool fromRight = sideAxis < 0 || PreferredBlindHoleOpeningSign(geometry, sideAxis, rightSign) == rightSign;
            Project(0.110, fromAbove ? 0.245 : 0.065);
            Project(fromRight ? 0.296 : 0.035, 0.155);
            drawingModel.ClearSelection2(true);
            drawingModel.EditRebuild3();
        }
        private static bool IsPlatePart(GeometryInfo geometry)
        {
            var sizes = new[] { geometry.LengthX, geometry.WidthY, geometry.HeightZ };
            Array.Sort(sizes);
            // Both in-plane dimensions must be at least five times the thickness.
            return sizes[0] > 0 && sizes[1] >= 5 * sizes[0];
        }

        private static bool HasMilledPocketLoops(ModelDoc2 source, GeometryInfo geometry)
        {
            double[] extents = { geometry.LengthX, geometry.WidthY, geometry.HeightZ };
            int thicknessAxis = Array.IndexOf(extents, extents.Min());
            if (thicknessAxis < 0 || extents[thicknessAxis] <= 0) return false;
            PartDoc part = source as PartDoc;
            Array bodies = part?.GetBodies2(0, true) as Array;
            if (bodies == null) return false;

            var broadFaces = new List<Face2>();
            double largestArea = 0;
            foreach (Body2 body in bodies)
            {
                Array faces = body.GetFaces() as Array;
                if (faces == null) continue;
                foreach (Face2 face in faces)
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface == null || !surface.IsPlane()) continue;
                    Array plane = surface.PlaneParams as Array;
                    if (plane == null || plane.Length < 6) continue;
                    double alignment = Math.Abs(
                        Convert.ToDouble(plane.GetValue(thicknessAxis), CultureInfo.InvariantCulture));
                    if (alignment < 0.995) continue;
                    double area = face.GetArea();
                    if (area <= 0) continue;
                    broadFaces.Add(face);
                    largestArea = Math.Max(largestArea, area);
                }
            }
            if (largestArea <= 0) return false;

            // A through-hole contributes a single circular inner loop. A milled
            // pocket adds a multi-edge, non-circular inner loop to the plate's
            // broad planar face. Ignore tiny loops such as slots/chamfers.
            foreach (Face2 face in broadFaces)
            {
                if (face.GetArea() < largestArea * 0.35) continue;
                Array loops = face.GetLoops() as Array;
                if (loops == null) continue;
                foreach (ILoop2 loop in loops)
                {
                    if (loop == null || loop.IsOuter() || loop.GetEdgeCount() < 4) continue;
                    Array edges = loop.GetEdges() as Array;
                    if (edges == null || edges.Length < 4) continue;
                    int lineEdges = 0;
                    foreach (Edge edge in edges)
                    {
                        Curve curve = edge?.GetCurve() as Curve;
                        if (curve != null && curve.IsLine()) lineEdges++;
                    }
                    if (lineEdges >= 2) return true;
                }
            }
            return false;
        }

        private static double CreateA3PlateViews(DrawingDoc drawing, ModelDoc2 drawingModel,
            string modelPath, GeometryInfo geometry)
        {
            double[] sizes = { geometry.LengthX, geometry.WidthY, geometry.HeightZ };
            int depthAxis = ChoosePrincipalViewingAxis(geometry, sizes);
            string[] positiveViews = { "*Right", "*Top", "*Front" };
            string[] negativeViews = { "*Left", "*Bottom", "*Back" };
            View Create(string orientation, double x, double y)
            {
                View view = drawing.CreateDrawViewFromModelView3(modelPath, orientation, x, y, 0) as View;
                if (view == null) throw new InvalidOperationException("Could not create plate view " + orientation + ".");
                return view;
            }
            int depthSign = PreferredBlindHoleOpeningSign(geometry, depthAxis, 1);
            View front = Create((depthSign > 0 ? positiveViews : negativeViews)[depthAxis], 0.222, 0.16);
            bool rotate = ViewHeight(front) > (GetOutlineValue(front, 2) - GetOutlineValue(front, 0)) * 1.05;
            if (rotate)
            {
                double[] initial = (double[])front.ModelToViewTransform.ArrayData;
                int initialX = GetProjectedAxis(initial, 0);
                double rotation = Math.PI / 2;
                if (initialX >= 0)
                {
                    double[] min = { geometry.MinX, geometry.MinY, geometry.MinZ };
                    int blindMouthBalance = 0;
                    foreach (HoleInfo hole in geometry.Holes)
                    {
                        if (!hole.IsBlind || !hole.HasCenterLocation) continue;
                        double[] direction = { hole.AxisDirectionX, hole.AxisDirectionY, hole.AxisDirectionZ };
                        if (Math.Abs(direction[initialX]) < 0.999) continue;
                        double[] center = { hole.CenterX, hole.CenterY, hole.CenterZ };
                        double relative = center[initialX] - min[initialX];
                        if (relative < 0.05) blindMouthBalance--;
                        else if (Math.Abs(relative - sizes[initialX]) < 0.05) blindMouthBalance++;
                    }
                    // Prefer an upper projection that looks into edge-drilled blind holes.
                    if (blindMouthBalance * Math.Sign(initial[initialX * 3]) < 0)
                        rotation = -rotation;
                }
                front.Angle += rotation;
                drawingModel.EditRebuild3();
            }
            double[] frontTransform = (double[])front.ModelToViewTransform.ArrayData;
            int xAxis = GetProjectedAxis(frontTransform, 0);
            int yAxis = GetProjectedAxis(frontTransform, 1);
            if (xAxis < 0 || yAxis < 0)
                throw new InvalidOperationException("Plate front view is not aligned with the part axes.");
            double xSign = Math.Sign(frontTransform[xAxis * 3]);
            double ySign = Math.Sign(frontTransform[yAxis * 3 + 1]);
            int topFallbackSign = ySign > 0 ? 1 : -1;
            int topSign = PreferredBlindHoleOpeningSign(geometry, yAxis, topFallbackSign);
            int sideFallbackSign = xSign * (rotate ? -1 : 1) > 0 ? 1 : -1;
            int sideSign = PreferredBlindHoleOpeningSign(geometry, xAxis, sideFallbackSign);
            View Project(double x, double y)
            {
                drawingModel.ClearSelection2(true);
                if (!drawingModel.Extension.SelectByID2(front.GetName2(), "DRAWINGVIEW",
                    0, 0, 0, false, 0, null, 0))
                    throw new InvalidOperationException("Could not select the plate principal view for projection.");
                View projected = drawing.CreateUnfoldedViewAt3(x, y, 0, false) as View;
                if (projected == null || !object.Equals(projected.GetBaseView(), front))
                    throw new InvalidOperationException("A plate auxiliary view was not linked to its principal view.");
                return projected;
            }
            View top = Project(0.222, 0.251);
            View side = Project(rotate ? 0.048 : 0.368, 0.16);
            drawingModel.EditRebuild3();

            // Approximately half the A3 sheet is reserved for this layout and
            // its dimension lanes. The A3 title block is below the front view.
            const double frontBottom = 0.108, topLimit = 0.280, rowGap = 0.033;
            double frontX = rotate ? 0.222 : 0.174;
            double sideX = rotate ? 0.048 : 0.368;
            double lowerHeight = Math.Max(UnscaledViewHeight(front), UnscaledViewHeight(side));
            double scale = Math.Min(ScaleForViewBox(front, 0.256, 0.126),
                Math.Min(ScaleForViewBox(top, 0.256, 0.054), ScaleForViewBox(side, 0.064, 0.126)));
            scale = Math.Min(scale, (topLimit - frontBottom - rowGap) / (lowerHeight + UnscaledViewHeight(top)));
            front.UseSheetScale = 0;
            front.ScaleDecimal = scale;
            top.UseSheetScale = 0;
            top.ScaleDecimal = scale;
            side.UseSheetScale = 0;
            side.ScaleDecimal = scale;
            drawingModel.EditRebuild3();

            double lowerHalf = Math.Max(ViewHeight(front), ViewHeight(side)) / 2;
            double topHalf = ViewHeight(top) / 2;
            double frontY = frontBottom + lowerHalf;
            double topY = Math.Min(topLimit - topHalf, Math.Max(0.251, frontY + lowerHalf + rowGap + topHalf));
            PlaceViewAt(front, frontX, frontY);
            PlaceViewAt(top, frontX, topY);
            PlaceViewAt(side, sideX, frontY);
            if (!top.AlignWithView((int)swAlignViewTypes_e.swAlignViewVerticalCenter, front) ||
                !side.AlignWithView((int)swAlignViewTypes_e.swAlignViewHorizontalCenter, front))
                throw new InvalidOperationException("SolidWorks could not align the plate projections.");
            drawingModel.EditRebuild3();
            RequireViewInBox(front, frontX, frontY, 0.266, lowerHalf * 2 + 0.004);
            RequireViewInBox(top, frontX, topY, 0.266, topHalf * 2 + 0.004);
            RequireViewInBox(side, sideX, frontY, 0.068, lowerHalf * 2 + 0.004);
            return scale;
        }

                private static int PreferredBlindHoleOpeningSign(GeometryInfo geometry, int axis, int fallbackSign)
        {
            if (geometry == null || geometry.Holes == null) return fallbackSign;
            double[] minimum = { geometry.MinX, geometry.MinY, geometry.MinZ };
            double[] maximum = { geometry.MaxX, geometry.MaxY, geometry.MaxZ };
            int openingsAtMinimum = 0;
            int openingsAtMaximum = 0;
            double tolerance = Math.Max(0.25, (maximum[axis] - minimum[axis]) * 0.0005);
            foreach (HoleInfo hole in geometry.Holes)
            {
                if (hole == null || !hole.IsBlind || !hole.HasCenterLocation) continue;
                double[] direction = { hole.AxisDirectionX, hole.AxisDirectionY, hole.AxisDirectionZ };
                if (Math.Abs(direction[axis]) < 0.999) continue;
                Edge edge = hole.TargetEdge as Edge;
                Curve curve = edge == null ? null : edge.GetCurve() as Curve;
                Array circle = curve == null ? null : curve.CircleParams as Array;
                if (circle == null || circle.Length < 3) continue;
                double opening = Convert.ToDouble(circle.GetValue(axis), CultureInfo.InvariantCulture) * 1000.0;
                if (opening - minimum[axis] <= tolerance) openingsAtMinimum++;
                else if (maximum[axis] - opening <= tolerance) openingsAtMaximum++;
            }
            if (openingsAtMinimum > openingsAtMaximum) return -1;
            if (openingsAtMaximum > openingsAtMinimum) return 1;
            return fallbackSign;
        }

        private sealed class AxisFeaturePresence
        {
            public int BlindPos;
            public int BlindNeg;
            public int ThroughCount;
            public int SlotCount;
            public int CurvedBoreCount;
            public bool HasAny => BlindPos > 0 || BlindNeg > 0 || ThroughCount > 0 || SlotCount > 0 || CurvedBoreCount > 0;
            public int BlindOn(int sign) => sign > 0 ? BlindPos : BlindNeg;
        }

        private static AxisFeaturePresence AnalyzeAxisFeatures(GeometryInfo geometry, int axis)
        {
            var presence = new AxisFeaturePresence();
            if (geometry == null || axis < 0 || axis > 2) return presence;
            double[] min = { geometry.MinX, geometry.MinY, geometry.MinZ };
            double[] max = { geometry.MaxX, geometry.MaxY, geometry.MaxZ };
            double span = Math.Max(0.0, max[axis] - min[axis]);
            double tol = Math.Max(0.25, span * 0.0005);

            foreach (HoleInfo hole in geometry.Holes ?? new List<HoleInfo>())
            {
                if (hole == null || !hole.HasCenterLocation) continue;
                double dir = axis == 0 ? hole.AxisDirectionX : axis == 1 ? hole.AxisDirectionY : hole.AxisDirectionZ;
                if (Math.Abs(dir) < 0.999) continue;

                if (IsCurvedMouthBore(hole))
                {
                    presence.CurvedBoreCount++;
                    continue;
                }
                if (hole.IsCounterbore && hole.CounterboreOpeningSign != 0)
                {
                    int openSign = Math.Sign(hole.CounterboreOpeningSign * dir);
                    if (openSign > 0) presence.BlindPos++;
                    else if (openSign < 0) presence.BlindNeg++;
                    else presence.ThroughCount++;
                    continue;
                }
                if (hole.IsBlind || (hole.IsThreaded && !hole.IsThrough))
                {
                    double c = axis == 0 ? hole.CenterX : axis == 1 ? hole.CenterY : hole.CenterZ;
                    if (c - min[axis] <= tol) presence.BlindNeg++;
                    else if (max[axis] - c <= tol) presence.BlindPos++;
                    else if (Math.Abs(c - min[axis]) < Math.Abs(max[axis] - c)) presence.BlindNeg++;
                    else presence.BlindPos++;
                    continue;
                }
                presence.ThroughCount++;
            }

            foreach (SlotInfo slot in geometry.Slots ?? new List<SlotInfo>())
            {
                if (slot == null) continue;
                double dir = axis == 0 ? slot.AxisDirectionX : axis == 1 ? slot.AxisDirectionY : slot.AxisDirectionZ;
                if (Math.Abs(dir) >= 0.999) presence.SlotCount++;
            }
            return presence;
        }

        private static int GetHoleOpeningSignOnAxis(GeometryInfo geometry, int axis, HoleInfo hole)
        {
            if (geometry == null || hole == null || !hole.HasCenterLocation || axis < 0 || axis > 2) return 0;
            double dir = axis == 0 ? hole.AxisDirectionX : axis == 1 ? hole.AxisDirectionY : hole.AxisDirectionZ;
            if (Math.Abs(dir) < 0.999) return 0;
            if (IsCurvedMouthBore(hole)) return 0;
            if (hole.IsCounterbore && hole.CounterboreOpeningSign != 0)
                return Math.Sign(hole.CounterboreOpeningSign * dir);
            if (!hole.IsBlind && !(hole.IsThreaded && !hole.IsThrough) && !(hole.IsCountersink && !hole.IsThrough))
                return 0;
            double[] min = { geometry.MinX, geometry.MinY, geometry.MinZ };
            double[] max = { geometry.MaxX, geometry.MaxY, geometry.MaxZ };
            double c = axis == 0 ? hole.CenterX : axis == 1 ? hole.CenterY : hole.CenterZ;
            double tol = Math.Max(0.25, (max[axis] - min[axis]) * 0.0005);
            if (c - min[axis] <= tol) return -1;
            if (max[axis] - c <= tol) return 1;
            return Math.Abs(c - min[axis]) < Math.Abs(max[axis] - c) ? -1 : 1;
        }

        private static bool AreOppositeSameHoles(GeometryInfo geometry, int axis, HoleInfo a, HoleInfo b)
        {
            if (geometry == null || a == null || b == null || ReferenceEquals(a, b) || axis < 0 || axis > 2)
                return false;
            int signA = GetHoleOpeningSignOnAxis(geometry, axis, a);
            if (signA == 0) return false;
            int signB = GetHoleOpeningSignOnAxis(geometry, axis, b);
            if (signB != -signA) return false;
            if (!string.Equals(HoleCalloutKey(a), HoleCalloutKey(b), StringComparison.Ordinal))
                return false;
            double[] ca = { a.CenterX, a.CenterY, a.CenterZ };
            double[] cb = { b.CenterX, b.CenterY, b.CenterZ };
            for (int i = 0; i < 3; i++)
                if (i != axis && Math.Abs(ca[i] - cb[i]) > 0.15) return false;
            return true;
        }

        private static bool HasOppositeSamePartner(GeometryInfo geometry, int axis, HoleInfo hole)
        {
            if (geometry?.Holes == null || hole == null || axis < 0 || axis > 2) return false;
            return geometry.Holes.Any(other => AreOppositeSameHoles(geometry, axis, hole, other));
        }

        private static bool AllOppositeSideHolesMatched(GeometryInfo geometry, int axis, int primarySign)
        {
            if (geometry?.Holes == null || axis < 0 || axis > 2 || primarySign == 0) return false;
            var primary = geometry.Holes.Where(h => GetHoleOpeningSignOnAxis(geometry, axis, h) == primarySign).ToList();
            var opposite = geometry.Holes.Where(h => GetHoleOpeningSignOnAxis(geometry, axis, h) == -primarySign).ToList();
            if (opposite.Count == 0) return true;
            if (primary.Count < opposite.Count) return false;
            var available = new List<HoleInfo>(primary);
            foreach (HoleInfo opp in opposite)
            {
                HoleInfo match = available.FirstOrDefault(p => AreOppositeSameHoles(geometry, axis, p, opp));
                if (match == null) return false;
                available.Remove(match);
            }
            return true;
        }

        private static bool IsBackSideBlindHole(GeometryInfo geometry, double[] transform, HoleInfo hole)
        {
            if (geometry == null || transform == null || transform.Length < 9 || hole == null || !hole.HasCenterLocation)
                return false;
            int axis = GetProjectedAxis(transform, 2);
            if (axis < 0) return false;
            double viewSign = Math.Sign(transform[axis * 3 + 2]);
            if (viewSign == 0) return false;
            int openSign = GetHoleOpeningSignOnAxis(geometry, axis, hole);
            return openSign != 0 && openSign * viewSign < 0;
        }

        private static bool HasOppositeView(List<View> views, double[] transform)
        {
            if (views == null || transform == null || transform.Length < 9) return false;
            double nx = transform[2], ny = transform[5], nz = transform[8];
            foreach (View other in views)
            {
                double[] o = other.ModelToViewTransform?.ArrayData as double[];
                if (o == null || o.Length < 9) continue;
                double dot = nx * o[2] + ny * o[5] + nz * o[8];
                if (dot <= -0.999) return true;
            }
            return false;
        }

        private static double CreateDynamicOrthographicViews(DrawingDoc drawing, ModelDoc2 drawingModel,
            string modelPath, GeometryInfo geometry, CylinderInfo turningAxis, bool a3,
            List<string> failures, out View mainView)
        {
            string[] positiveViews = { "*Right", "*Top", "*Front" };
            string[] negativeViews = { "*Left", "*Bottom", "*Back" };
            double[] extents = { geometry.LengthX, geometry.WidthY, geometry.HeightZ };
            bool isTurning = turningAxis != null;
            bool isPlate = !isTurning && IsPlatePart(geometry);

            // 1. Choose & create the Principal (Main) orthographic view.
            int depthAxis;
            int axialIndex = isTurning ? TurningAxisIndex(turningAxis) : -1;
            if (isTurning)
            {
                int fallbackAxis = axialIndex == 2 ? 0 : 2;
                depthAxis = ChoosePrincipalViewingAxis(geometry, extents, axialIndex, fallbackAxis);
            }
            else
            {
                depthAxis = ChoosePrincipalViewingAxis(geometry, extents);
            }
            int frontSign = PreferredBlindHoleOpeningSign(geometry, depthAxis, 1);
            string mainOrientation = (frontSign > 0 ? positiveViews : negativeViews)[depthAxis];

            View main = drawing.CreateDrawViewFromModelView3(modelPath, mainOrientation, 0.150, 0.170, 0) as View;
            if (main == null)
                throw new InvalidOperationException("SolidWorks could not create the principal orthographic view.");
            drawingModel.EditRebuild3();

            // Orient main view horizontally (turning axis horizontal; tall plates rotated 90 deg).
            bool rotated = false;
            if (isTurning)
            {
                if (GetProjectedAxis(main.ModelToViewTransform?.ArrayData as double[], 1) == axialIndex)
                {
                    main.Angle += Math.PI / 2.0;
                    rotated = true;
                }
            }
            else if (isPlate && a3 && ViewHeight(main) > ViewWidth(main) * 1.05)
            {
                double[] initial = main.ModelToViewTransform?.ArrayData as double[];
                int initialX = GetProjectedAxis(initial, 0);
                double rotation = Math.PI / 2.0;
                if (initialX >= 0)
                {
                    double[] min = { geometry.MinX, geometry.MinY, geometry.MinZ };
                    int blindMouthBalance = 0;
                    foreach (HoleInfo hole in geometry.Holes)
                    {
                        if (!hole.IsBlind || !hole.HasCenterLocation) continue;
                        double[] direction = { hole.AxisDirectionX, hole.AxisDirectionY, hole.AxisDirectionZ };
                        if (Math.Abs(direction[initialX]) < 0.999) continue;
                        double[] center = { hole.CenterX, hole.CenterY, hole.CenterZ };
                        double relative = center[initialX] - min[initialX];
                        if (relative < 0.05) blindMouthBalance--;
                        else if (Math.Abs(relative - extents[initialX]) < 0.05) blindMouthBalance++;
                    }
                    if (blindMouthBalance * Math.Sign(initial[initialX * 3]) < 0)
                        rotation = -rotation;
                }
                main.Angle += rotation;
                rotated = true;
            }
            if (rotated) drawingModel.EditRebuild3();

            double[] mainTransform = main.ModelToViewTransform?.ArrayData as double[];
            int xAxis = GetProjectedAxis(mainTransform, 0);
            int yAxis = GetProjectedAxis(mainTransform, 1);
            if (xAxis < 0 || yAxis < 0)
                throw new InvalidOperationException("Principal view is not aligned with model axes.");
            int rightSign = Math.Sign(mainTransform[xAxis * 3]);
            int upSign = Math.Sign(mainTransform[yAxis * 3 + 1]);

            // 2. Plan ONLY the orthographic views required to represent all geometry:
            // strictly 1 Principal view (Main) + at most 4 direct secondary views
            // (Above, Below, Left, Right) projected 1-hop from Main.
            // Never create a 2-hop Back view; sparse back-face features are shown
            // with hidden (dashed) lines and dimensioned directly on Main.
            var yFeatures = AnalyzeAxisFeatures(geometry, yAxis);
            var xFeatures = AnalyzeAxisFeatures(geometry, xAxis);

            bool needAbove = false, needBelow = false, needRight = false, needLeft = false;

            if (isTurning)
            {
                // Turning parts: Above/Below only needed if radial features exist along yAxis.
                if (yFeatures.BlindOn(upSign) > 0 && yFeatures.BlindOn(-upSign) > 0)
                {
                    if (AllOppositeSideHolesMatched(geometry, yAxis, upSign)) needAbove = true;
                    else if (AllOppositeSideHolesMatched(geometry, yAxis, -upSign)) needBelow = true;
                    else { needAbove = true; needBelow = true; }
                }
                else
                {
                    if (yFeatures.BlindOn(upSign) > 0) needAbove = true;
                    if (yFeatures.BlindOn(-upSign) > 0) needBelow = true;
                    if (!needAbove && !needBelow && yFeatures.HasAny) needAbove = true;
                }

                // Axial end views: if both ends have identical opposite-same holes, keep only 1 end view
                // (dimensioned with "Opposite same"); otherwise create both if unique holes exist on both ends.
                if (xFeatures.BlindOn(rightSign) > 0 && xFeatures.BlindOn(-rightSign) > 0)
                {
                    if (AllOppositeSideHolesMatched(geometry, xAxis, rightSign)) needRight = true;
                    else if (AllOppositeSideHolesMatched(geometry, xAxis, -rightSign)) needLeft = true;
                    else { needRight = true; needLeft = true; }
                }
                else
                {
                    if (xFeatures.BlindOn(rightSign) > 0) needRight = true;
                    if (xFeatures.BlindOn(-rightSign) > 0) needLeft = true;
                    if (!needRight && !needLeft)
                    {
                        int prefAxial = PreferredBlindHoleOpeningSign(geometry, xAxis, rightSign);
                        if (prefAxial == rightSign) needRight = true;
                        else needLeft = true;
                    }
                }
            }
            else
            {
                // Vertical pair (Above / Below) along yAxis:
                // If all blind/directional holes on one side are identical opposite-same mirrors of the
                // other side, create only 1 view and dimension them with "Opposite same".
                if (yFeatures.BlindOn(upSign) > 0 && yFeatures.BlindOn(-upSign) > 0)
                {
                    if (AllOppositeSideHolesMatched(geometry, yAxis, upSign)) needAbove = true;
                    else if (AllOppositeSideHolesMatched(geometry, yAxis, -upSign)) needBelow = true;
                    else { needAbove = true; needBelow = true; }
                }
                else
                {
                    if (yFeatures.BlindOn(upSign) > 0) needAbove = true;
                    if (yFeatures.BlindOn(-upSign) > 0) needBelow = true;
                    if (!needAbove && !needBelow && yFeatures.HasAny)
                    {
                        int prefY = PreferredBlindHoleOpeningSign(geometry, yAxis, upSign);
                        if (prefY == upSign) needAbove = true;
                        else needBelow = true;
                    }
                }

                // Horizontal pair (Right / Left) along xAxis:
                if (xFeatures.BlindOn(rightSign) > 0 && xFeatures.BlindOn(-rightSign) > 0)
                {
                    if (AllOppositeSideHolesMatched(geometry, xAxis, rightSign)) needRight = true;
                    else if (AllOppositeSideHolesMatched(geometry, xAxis, -rightSign)) needLeft = true;
                    else { needRight = true; needLeft = true; }
                }
                else
                {
                    if (xFeatures.BlindOn(rightSign) > 0) needRight = true;
                    if (xFeatures.BlindOn(-rightSign) > 0) needLeft = true;
                    if (!needRight && !needLeft && xFeatures.HasAny)
                    {
                        int prefX = PreferredBlindHoleOpeningSign(geometry, xAxis, rightSign);
                        if (prefX == rightSign) needRight = true;
                        else needLeft = true;
                    }
                }

                // Ensure the 3rd axis (depthAxis) is always shown by at least one perpendicular view.
                if (!needAbove && !needBelow && !needRight && !needLeft) needAbove = true;

                // For non-plate 3D blocks (or plates with chamfers), include both a vertical and horizontal
                // candidate so side steps/chamfers are captured; Stage 2 prunes any view with 0 dims!
                // For pure simple flat plates with no xAxis/yAxis features and no chamfers, keep only 1 side view upfront (faster!).
                if (!needAbove && !needBelow && (!isPlate || geometry.Chamfers.Count > 0))
                    needAbove = true;
                if (!needRight && !needLeft && (!isPlate || geometry.Chamfers.Count > 0))
                    needRight = true;
            }

            View ProjectFrom(View parentView, double targetX, double targetY)
            {
                drawingModel.ClearSelection2(true);
                if (!drawingModel.Extension.SelectByID2(parentView.GetName2(), "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0))
                    throw new InvalidOperationException("SolidWorks could not select " + parentView.GetName2() + " for projection.");
                View projected = drawing.CreateUnfoldedViewAt3(targetX, targetY, 0, false) as View;
                if (projected == null || !object.Equals(projected.GetBaseView(), parentView))
                    throw new InvalidOperationException("SolidWorks could not create a projected view linked to " + parentView.GetName2() + ".");
                return projected;
            }

            // Create ALL secondary views strictly as direct 1-hop projections from Main (Above/Below/Left/Right).
            double[] mainPos = main.Position as double[];
            double mx0 = mainPos != null && mainPos.Length >= 2 ? mainPos[0] : 0.150;
            double my0 = mainPos != null && mainPos.Length >= 2 ? mainPos[1] : 0.170;
            if (needAbove) ProjectFrom(main, mx0, my0 + 0.085);
            if (needBelow) ProjectFrom(main, mx0, my0 - 0.085);
            if (needRight) ProjectFrom(main, mx0 + 0.140, my0);
            if (needLeft) ProjectFrom(main, mx0 - 0.140, my0);

            drawingModel.ClearSelection2(true);
            drawingModel.EditRebuild3();

            mainView = main;
            int createdCount = 1 + (needAbove ? 1 : 0) + (needBelow ? 1 : 0) + (needRight ? 1 : 0) + (needLeft ? 1 : 0);
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "[VIEW] Planned {0} orthographic view(s) directly around Main({1}):{2}{3}{4}{5}",
                createdCount, mainOrientation,
                needAbove ? " +Above" : "", needBelow ? " +Below" : "",
                needLeft ? " +Left" : "", needRight ? " +Right" : ""));

            return LayoutOrthographicViews(drawing, drawingModel, main, a3, isTurning, failures, rescale: true);
        }

        private static double LayoutOrthographicViews(DrawingDoc drawing, ModelDoc2 drawingModel,
            View main, bool a3, bool isTurning, List<string> failures, bool rescale)
        {
            if (main == null) return 1.0;
            double[] mainTransform = main.ModelToViewTransform?.ArrayData as double[];
            View above = null, below = null, left = null, right = null;
            var extras = new List<View>();

            for (View v = (drawing.GetFirstView() as View)?.GetNextView() as View;
                v != null; v = v.GetNextView() as View)
            {
                if (!IsDimensionView(v) || object.Equals(v, main)) continue;
                double[] vt = v.ModelToViewTransform?.ArrayData as double[];
                var side = JISProjectionRules.GetThirdAngleSide(mainTransform, vt);
                if (side == JISProjectionSide.Above && above == null) above = v;
                else if (side == JISProjectionSide.Below && below == null) below = v;
                else if (side == JISProjectionSide.Left && left == null) left = v;
                else if (side == JISProjectionSide.Right && right == null) right = v;
                else extras.Add(v);
            }

            // Usable orthographic band (clears A3 title block & lower-left Isometric at y <= 0.100).
            double bandLeft = a3 ? 0.024 : 0.018;
            double bandRight = a3 ? 0.396 : 0.282;
            double bandBottom = a3 ? 0.108 : 0.055;
            double bandTop = a3 ? 0.280 : 0.198;

            int numColGaps = (left != null ? 1 : 0) + (right != null ? 1 : 0);
            int numRowGaps = (above != null ? 1 : 0) + (below != null ? 1 : 0);
            double colGap = a3 ? (numColGaps >= 2 ? 0.026 : 0.032) : 0.020;
            double rowGap = a3 ? (numRowGaps >= 2 ? 0.024 : 0.032) : 0.020;

            double uWMain = UnscaledViewWidth(main);
            double uHMain = UnscaledViewHeight(main);
            double uWLeft = left != null ? UnscaledViewWidth(left) : 0;
            double uHLeft = left != null ? UnscaledViewHeight(left) : 0;
            double uWRight = right != null ? UnscaledViewWidth(right) : 0;
            double uHRight = right != null ? UnscaledViewHeight(right) : 0;
            double uWAbove = above != null ? UnscaledViewWidth(above) : 0;
            double uHAbove = above != null ? UnscaledViewHeight(above) : 0;
            double uWBelow = below != null ? UnscaledViewWidth(below) : 0;
            double uHBelow = below != null ? UnscaledViewHeight(below) : 0;

            double centerColUW = Math.Max(uWMain, Math.Max(uWAbove, uWBelow));
            double mainRowUH = Math.Max(uHMain, Math.Max(uHLeft, uHRight));

            double totalUW = uWLeft + centerColUW + uWRight;
            double totalUH = uHBelow + mainRowUH + uHAbove;

            double availW = Math.Max(0.05, (bandRight - bandLeft) - numColGaps * colGap);
            double availH = Math.Max(0.05, (bandTop - bandBottom) - numRowGaps * rowGap);

            double scale = Math.Abs(main.ScaleDecimal);
            if (rescale)
            {
                // Leave ~10% breathing room for outer ordinate dimension lanes.
                scale = Math.Min((availW * 0.90) / Math.Max(0.001, totalUW),
                                 (availH * 0.92) / Math.Max(0.001, totalUH));
                scale = Math.Max(0.05, Math.Min(8.0, scale));

                main.UseSheetScale = 0;
                main.ScaleDecimal = scale;
                // Keep every projected child view locked to Main's parent scale (single-root hierarchy).
                var children = new[] { above, below, left, right }.Concat(extras).Where(v => v != null);
                foreach (View v in children)
                {
                    v.UseSheetScale = 0;
                    v.UseParentScale = true;
                }
            }

            // Compute analytical scaled sizes (avoids an extra intermediate EditRebuild3!).
            double wMain = centerColUW * scale;
            double wLeft = uWLeft * scale;
            double wRight = uWRight * scale;
            double hMainRow = mainRowUH * scale;
            double hAbove = uHAbove * scale;
            double hBelow = uHBelow * scale;

            double totalW = wLeft + wMain + wRight + numColGaps * colGap;
            double totalH = hBelow + hMainRow + hAbove + numRowGaps * rowGap;

            double startX = bandLeft + Math.Max(0, (bandRight - bandLeft - totalW) / 2.0);
            double startY = bandBottom + Math.Max(0, (bandTop - bandBottom - totalH) / 2.0);

            double curX = startX;
            double leftX = 0, mainX = 0, rightX = 0;
            if (left != null) { leftX = curX + wLeft / 2.0; curX += wLeft + colGap; }
            mainX = curX + wMain / 2.0; curX += wMain;
            if (right != null) { curX += colGap; rightX = curX + wRight / 2.0; }

            double curY = startY;
            double belowY = 0, mainY = 0, aboveY = 0;
            if (below != null) { belowY = curY + hBelow / 2.0; curY += hBelow + rowGap; }
            mainY = curY + hMainRow / 2.0; curY += hMainRow;
            if (above != null) { curY += rowGap; aboveY = curY + hAbove / 2.0; }

            // Preserve TRUE orthographic projection alignment (Origin, NOT Center!) so all edges
            // and holes stay collinear across Main -> Above/Below/Left/Right.
            if (!isTurning)
            {
                if (above != null) above.AlignWithView((int)swAlignViewTypes_e.swAlignViewVerticalOrigin, main);
                if (below != null) below.AlignWithView((int)swAlignViewTypes_e.swAlignViewVerticalOrigin, main);
                if (left != null) left.AlignWithView((int)swAlignViewTypes_e.swAlignViewHorizontalOrigin, main);
                if (right != null) right.AlignWithView((int)swAlignViewTypes_e.swAlignViewHorizontalOrigin, main);
            }

            // Place Main first, then read Main's exact settled position and move each projected view
            // ONLY along its free projection axis so origin alignment is never disturbed.
            PlaceViewAt(main, mainX, mainY);
            double[] mp = main.Position as double[];
            double settledX = mp != null && mp.Length >= 2 ? mp[0] : mainX;
            double settledY = mp != null && mp.Length >= 2 ? mp[1] : mainY;
            if (above != null) PlaceViewAt(above, settledX, aboveY);
            if (below != null) PlaceViewAt(below, settledX, belowY);
            if (left != null) PlaceViewAt(left, leftX, settledY);
            if (right != null) PlaceViewAt(right, rightX, settledY);

            drawingModel.EditRebuild3();
            return scale;
        }

        private static bool HasMeaningfulDimensions(View view)
        {
            if (view == null) return false;
            if (view.GetNoteCount() > 0) return true;
            foreach (DisplayDimension dim in ViewDimensions(view))
            {
                if (IsOrdinateDimension(dim))
                {
                    var d = dim.GetDimension2(0);
                    if (d != null && Math.Abs(d.SystemValue) <= 1e-7) continue;
                }
                return true;
            }
            return false;
        }

        private static void PruneEmptyOrthographicViews(DrawingDoc drawing, ModelDoc2 drawingModel,
            View mainView, bool a3, bool isTurning, List<string> failures)
        {
            if (mainView == null) return;
            var allOrtho = new List<View>();
            for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                view != null; view = view.GetNextView() as View)
            {
                if (IsDimensionView(view)) allOrtho.Add(view);
            }

            var hasDims = new HashSet<string>(StringComparer.Ordinal);
            hasDims.Add(mainView.GetName2());
            foreach (View v in allOrtho)
            {
                if (HasMeaningfulDimensions(v)) hasDims.Add(v.GetName2());
            }

            // Never delete a view that is the parent of a kept child view (e.g., Main -> Right -> Back).
            var requiredAsParent = new HashSet<string>(StringComparer.Ordinal);
            foreach (View v in allOrtho)
            {
                if (!hasDims.Contains(v.GetName2())) continue;
                View p = v.GetBaseView() as View;
                while (p != null)
                {
                    requiredAsParent.Add(p.GetName2());
                    p = p.GetBaseView() as View;
                }
            }

            // Delete leaf empty views first (children before parents) so SolidWorks never blocks deletion.
            var toDelete = allOrtho
                .Where(v => !hasDims.Contains(v.GetName2()) && !requiredAsParent.Contains(v.GetName2()))
                .OrderByDescending(v => v.GetBaseView() != null && !object.Equals(v.GetBaseView(), mainView) ? 1 : 0)
                .Select(v => v.GetName2())
                .ToList();

            if (toDelete.Count == 0)
            {
                Logger.Info("[VIEW] Final orthographic views: " + allOrtho.Count + " (none pruned)");
                return;
            }

            int deleted = 0;
            foreach (string viewName in toDelete)
            {
                drawingModel.ClearSelection2(true);
                if (drawingModel.Extension.SelectByID2(viewName, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0) &&
                    drawingModel.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed))
                {
                    deleted++;
                    Logger.Info("[VIEW] Pruned empty view (0 dimensions/notes): " + viewName);
                }
            }
            drawingModel.ClearSelection2(true);

            if (deleted > 0)
            {
                // Re-center remaining views cleanly at their existing scale (never rescale after
                // notes/dimensions are placed; for turning parts keep main anchored for sheet leaders).
                if (!isTurning)
                    LayoutOrthographicViews(drawing, drawingModel, mainView, a3, isTurning: false, failures, rescale: false);
                else
                    drawingModel.EditRebuild3();
            }
            Logger.Info("[VIEW] Final orthographic views: " + (allOrtho.Count - deleted) + " (pruned " + deleted + ")");
        }

        private static void VerifyProjectedViewLayout(DrawingDoc drawing)
        {
            var views = new List<View>();
            for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                view != null; view = view.GetNextView() as View)
                if (IsDimensionView(view)) views.Add(view);

            var roots = views.Where(view => view.GetBaseView() == null).ToList();
            if (views.Count < 1 || views.Count > 5 || roots.Count != 1)
                throw new InvalidOperationException("Third-angle layout requires one principal view and at most four secondary views projected directly from it.");
            View main = roots[0];
            foreach (View view in views.Where(view => view.GetName2() != main.GetName2()))
            {
                View parent = view.GetBaseView() as View;
                if (parent == null || !object.Equals(parent, main))
                    throw new InvalidOperationException(view.GetName2() + " must be projected directly from the principal view (Main).");
                var parentPosition = parent.Position as double[];
                var position = view.Position as double[];
                if (parentPosition == null || position == null)
                    throw new InvalidOperationException("Could not verify third-angle view positions.");
                double dx = position[0] - parentPosition[0];
                double dy = position[1] - parentPosition[1];
                var side = JISProjectionRules.GetThirdAngleSide(
                    parent.ModelToViewTransform?.ArrayData as double[],
                    view.ModelToViewTransform?.ArrayData as double[]);
                bool inCorrectDirection = side == JISProjectionSide.Right ? dx > Math.Abs(dy) :
                    side == JISProjectionSide.Left ? -dx > Math.Abs(dy) :
                    side == JISProjectionSide.Above ? dy > Math.Abs(dx) :
                    side == JISProjectionSide.Below && -dy > Math.Abs(dx);
                if (!inCorrectDirection)
                    throw new InvalidOperationException(view.GetName2() + " is on the wrong side for third-angle projection.");
            }
        }

        private static void SetOrthographicViewsToHiddenLineRemoved(DrawingDoc drawing, ModelDoc2 drawingModel,
            GeometryInfo geometry, List<string> failures, string modelPath)
        {
            View sheet = drawing.GetFirstView() as View;
            bool anyHiddenVisible = false;
            for (View view = sheet == null ? null : sheet.GetNextView() as View;
                view != null; view = view.GetNextView() as View)
            {
                if (!IsDimensionView(view)) continue;
                bool isMainRoot = view.GetBaseView() == null;
                int backSideHoles = 0;
                if (isMainRoot && geometry?.Holes != null && geometry.Holes.Count > 0)
                {
                    double[] t = view.ModelToViewTransform?.ArrayData as double[];
                    int viewAxis = GetProjectedAxis(t, 2);
                    // Only enable dashed hidden lines on Main for back-side holes that do NOT already
                    // have an identical opposite-same front-side partner (those are dimensioned cleanly
                    // from the front side with "Opposite same").
                    backSideHoles = geometry.Holes.Count(h => h != null &&
                        IsFaceOnToHole(t, h) && IsBackSideBlindHole(geometry, t, h) &&
                        !HasOppositeSamePartner(geometry, viewAxis, h));
                }
                if (backSideHoles > 0)
                {
                    // Main view shows sparse back-side blind/counterbore holes as dashed hidden lines
                    // so they can be dimensioned directly on Main without adding a 2-hop Back view.
                    if (!view.SetDisplayMode3(false, (int)swDisplayMode_e.swHIDDEN_GREYED, false, false))
                        failures.Add(Path.GetFileName(modelPath) + ": could not enable hidden lines on " + view.GetName2() + ".");
                    else
                    {
                        anyHiddenVisible = true;
                        Logger.Info("[VIEW] Enabled hidden (dashed) lines on " + view.GetName2() +
                            " for " + backSideHoles + " back-side hole(s).");
                    }
                }
                else
                {
                    if (!view.SetDisplayMode3(false, (int)swDisplayMode_e.swHIDDEN, false, false))
                        failures.Add(Path.GetFileName(modelPath) + ": could not hide hidden lines in " + view.GetName2() + ".");
                }
            }
            if (anyHiddenVisible && drawingModel != null)
                drawingModel.EditRebuild3();
        }
        private static CylinderInfo FindTurningAxis(GeometryInfo geometry)
        {
            double[] extents = { geometry.LengthX, geometry.WidthY, geometry.HeightZ };
            return geometry.Cylinders
                .Where(c => c != null && c.IsExteriorCylinder && c.HasAxialExtent)
                .OrderByDescending(c => c.Diameter)
                .FirstOrDefault(c =>
                {
                    int axis = TurningAxisIndex(c);
                    double[] cross = extents.Where((_, index) => index != axis).ToArray();
                    return c.Diameter >= cross.Max() * 0.95 &&
                        geometry.Cylinders.Where(other => other.IsExteriorCylinder &&
                            other.HasAxialExtent && SameCylinderAxisLine(c, other))
                            .Sum(other => Math.Abs(other.AxialEndMm - other.AxialStartMm)) >= extents[axis] * 0.5;
                });
        }

        private static int TurningAxisIndex(CylinderInfo cylinder)
        {
            double[] axes = { Math.Abs(cylinder.DirectionX), Math.Abs(cylinder.DirectionY), Math.Abs(cylinder.DirectionZ) };
            return Array.IndexOf(axes, axes.Max());
        }

                private static bool SameCylinderAxisLine(CylinderInfo first, CylinderInfo second)
        {
            double firstLength = Math.Sqrt(first.DirectionX * first.DirectionX + first.DirectionY * first.DirectionY + first.DirectionZ * first.DirectionZ);
            double secondLength = Math.Sqrt(second.DirectionX * second.DirectionX + second.DirectionY * second.DirectionY + second.DirectionZ * second.DirectionZ);
            if (firstLength <= 1e-9 || secondLength <= 1e-9) return false;
            double ax = first.DirectionX / firstLength, ay = first.DirectionY / firstLength, az = first.DirectionZ / firstLength;
            double bx = second.DirectionX / secondLength, by = second.DirectionY / secondLength, bz = second.DirectionZ / secondLength;
            if (Math.Abs(ax * bx + ay * by + az * bz) < 0.995) return false;
            double dx = second.OriginX - first.OriginX, dy = second.OriginY - first.OriginY, dz = second.OriginZ - first.OriginZ;
            double px = dy * az - dz * ay, py = dz * ax - dx * az, pz = dx * ay - dy * ax;
            return Math.Sqrt(px * px + py * py + pz * pz) <= 0.5;
        }
        private static void PlaceViewAt(View view, double centerX, double centerY)
        {
            view.Position = new double[] { centerX, centerY, 0 };
        }

        private static double ScaleForViewBox(View view, double maxWidth, double maxHeight)
        {
            double width = Math.Max(0.001, GetOutlineValue(view, 2) - GetOutlineValue(view, 0));
            double height = Math.Max(0.001, GetOutlineValue(view, 3) - GetOutlineValue(view, 1));
            double factor = Math.Min(maxWidth / width, maxHeight / height);
            factor = Math.Min(8.0, factor);
            return Math.Abs(view.ScaleDecimal) * factor;
        }

        private static double ViewWidth(View view)
        {
            return Math.Max(0.001, GetOutlineValue(view, 2) - GetOutlineValue(view, 0));
        }

        private static double UnscaledViewWidth(View view)
        {
            return ViewWidth(view) / Math.Abs(view.ScaleDecimal);
        }

        private static double ViewHeight(View view)
        {
            return Math.Max(0.001, GetOutlineValue(view, 3) - GetOutlineValue(view, 1));
        }

        private static double UnscaledViewHeight(View view)
        {
            return ViewHeight(view) / Math.Abs(view.ScaleDecimal);
        }

        private static void RequireViewInBox(View view, double x, double y, double width, double height)
        {
            if (GetOutlineValue(view, 0) < x - width / 2 ||
                GetOutlineValue(view, 1) < y - height / 2 ||
                GetOutlineValue(view, 2) > x + width / 2 ||
                GetOutlineValue(view, 3) > y + height / 2)
                throw new InvalidOperationException(view.GetName2() + " does not fit its reserved A3 drawing area.");
        }

        private static double GetOutlineValue(View view, int index)
        {
            Array outline = view.GetOutline() as Array;
            return outline == null || outline.Length <= index ? 0 :
                Convert.ToDouble(outline.GetValue(index), CultureInfo.InvariantCulture);
        }
        private static void GetViewGroupBounds(List<View> views, out double minX, out double minY,
            out double maxX, out double maxY)
        {
            minX = double.PositiveInfinity;
            minY = double.PositiveInfinity;
            maxX = double.NegativeInfinity;
            maxY = double.NegativeInfinity;
            foreach (View view in views)
            {
                Array outline = view.GetOutline() as Array;
                if (outline == null || outline.Length < 4) continue;
                minX = Math.Min(minX, Convert.ToDouble(outline.GetValue(0), CultureInfo.InvariantCulture));
                minY = Math.Min(minY, Convert.ToDouble(outline.GetValue(1), CultureInfo.InvariantCulture));
                maxX = Math.Max(maxX, Convert.ToDouble(outline.GetValue(2), CultureInfo.InvariantCulture));
                maxY = Math.Max(maxY, Convert.ToDouble(outline.GetValue(3), CultureInfo.InvariantCulture));
            }
        }
        private static void AddOverallDimensions(
            ISldWorks app, DrawingDoc drawing, ModelDoc2 drawingModel, ModelDoc2 source, GeometryInfo bounds, TransitionCache transitions,
            List<string> failures, string modelPath, bool suppressPositionDimensions, Action<string> progress,
            CylinderInfo cachedTurningAxis = null, ViewEdgeCache viewEdgeCache = null)
        {
            var candidates = new List<Tuple<View, double, double, double[]>>();
            View sheetView = drawing.GetFirstView() as View;
            View candidate = sheetView?.GetNextView() as View;
            while (candidate != null)
            {
                int viewType = candidate.Type;
                if (IsDimensionView(candidate))
                {
                    Array outline = candidate.GetOutline() as Array;
                    if (outline != null && outline.Length >= 4)
                    {
                        double x0 = Convert.ToDouble(outline.GetValue(0), CultureInfo.InvariantCulture);
                        double y0 = Convert.ToDouble(outline.GetValue(1), CultureInfo.InvariantCulture);
                        double x1 = Convert.ToDouble(outline.GetValue(2), CultureInfo.InvariantCulture);
                        double y1 = Convert.ToDouble(outline.GetValue(3), CultureInfo.InvariantCulture);
                        if (x1 > x0 && y1 > y0)
                            candidates.Add(Tuple.Create(candidate, x1 - x0, y1 - y0,
                                new double[] { x0, y0, x1, y1 }));
                    }
                }
                candidate = candidate.GetNextView() as View;
            }

            try
            {
                int ordinateOption = (int)swUserPreferenceOption_e.swDetailingOrdinateDimension;
                drawingModel.Extension.SetUserPreferenceToggle(
                    (int)swUserPreferenceToggle_e.swDetailingOrdinateDisplayAsChain, ordinateOption, true);
                drawingModel.Extension.SetUserPreferenceToggle(
                    (int)swUserPreferenceToggle_e.swDetailingDimsAutoJogOrdinates, ordinateOption, true);
                ReportProgress(progress, 68, "Measuring exact part extents");
                SetExactOrdinateExtents(source, bounds);
                var overallAxes = new HashSet<int>();
                var profileStations = new HashSet<string>(StringComparer.Ordinal);
                var dimensionWarnings = new List<string>();
                var orthographic = candidates;
                View datumView = orthographic.OrderByDescending(v => v.Item1.GetBaseView() == null).ThenByDescending(v => v.Item2 * v.Item3)
                    .Select(v => v.Item1).FirstOrDefault();
                CylinderInfo turning = cachedTurningAxis;
                if (turning != null)
                    datumView = orthographic.Select(v => v.Item1).FirstOrDefault(v =>
                        GetProjectedAxis(v.ModelToViewTransform?.ArrayData as double[], 0) == TurningAxisIndex(turning));
                double[] sharedDatumMm = turning == null ? GetLargestProjectionDatum(source, bounds, datumView) :
                    GetTurningDatum(bounds, datumView, turning);
                if (sharedDatumMm == null)
                    throw new InvalidOperationException("Could not derive a shared datum from the largest orthographic projection.");
                ReportProgress(progress, 69, "Reading excluded transition edges");
                HashSet<object> excludedEdges = GetExcludedFeatureEdges(bounds);
                var shoulderStationCache = new Dictionary<int, List<double>>();
                var vertexStationCache = new Dictionary<int, List<double>>();
                ReportProgress(progress, 69, "Reading model edge endpoints");
                bool importedStep = (source.GetPathName() ?? "").IndexOf(Path.DirectorySeparatorChar + "STEP References" +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) >= 0;
                // Read model-side shoulder planes for compact STEP parts when detailing the main view.
                // Keep the lightweight path for large imports, including embossed text.
                const int detailedStepEdgeLimit = 200;
                var stepBodies = importedStep && !suppressPositionDimensions &&
                    bounds.Holes.Count(hole => hole != null) < 30
                    ? (source as PartDoc)?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array : null;
                bool useFullProfile = !importedStep || (stepBodies != null && stepBodies.Length > 0 &&
                    stepBodies.OfType<Body2>().Sum(body => body.GetEdgeCount()) <= detailedStepEdgeLimit);
                List<double[]> modelVertices = importedStep ? null : GetModelVertexCoordinates(source);
                MathUtility mathUtility = app.GetMathUtility() as MathUtility;
                foreach (var item in orthographic.Where(v => turning == null || object.Equals(v.Item1, datumView))
                    .OrderByDescending(v => object.Equals(v.Item1, datumView)).ThenByDescending(v => v.Item2 * v.Item3))
                {
                    try
                    {
                        ReportProgress(progress, 70, "Dimensioning " + item.Item1.GetName2());
                        AddNativeOrdinateDimensions(drawingModel, drawing, item.Item1, source,
                            mathUtility, bounds, item.Item4, item.Item2, item.Item3,
                            excludedEdges, transitions, shoulderStationCache, vertexStationCache, modelVertices,
                            sharedDatumMm, overallAxes, profileStations, dimensionWarnings, suppressPositionDimensions, turning != null,
                            item.Item1.GetName2() == datumView.GetName2(), progress, useFullProfile,
                            turning, viewEdgeCache);
                    }
                    catch (Exception ex)
                    {
                        dimensionWarnings.Add(item.Item1.GetName2() + ": ordinate creation failed: " + ex.Message);
                    }
                }
                foreach (string warning in dimensionWarnings)
                    failures.Add(Path.GetFileName(modelPath) + ": " + warning);
                if (turning != null) AddTurningDiameters(drawing, drawingModel, datumView, mathUtility, bounds, turning, failures);
                else
                {
                    AddExteriorCylinderDimensions(drawing, drawingModel, mathUtility, bounds, failures, viewEdgeCache);
                    if (overallAxes.Count < 3)
                        failures.Add(Path.GetFileName(modelPath) + ": SolidWorks created overall dimensions for " +
                            overallAxes.Count + " of 3 model axes.");
                }
            }
            catch (Exception ex)
            {
                failures.Add(Path.GetFileName(modelPath) + ": datum dimensions skipped (" + ex.Message + ").");
            }
        }

        private static double[] GetLargestProjectionDatum(ModelDoc2 source, GeometryInfo bounds, View view)
        {
            if (view == null) return null;
            double[] transform = view.ModelToViewTransform?.ArrayData as double[];
            if (transform == null || transform.Length < 9) return null;
            int horizontalAxis = GetProjectedAxis(transform, 0);
            int verticalAxis = GetProjectedAxis(transform, 1);
            if (horizontalAxis < 0 || verticalAxis < 0 || horizontalAxis == verticalAxis) return null;
            int depthAxis = 3 - horizontalAxis - verticalAxis;
            double[] minimum = { bounds.MinX, bounds.MinY, bounds.MinZ };
            double[] maximum = { bounds.MaxX, bounds.MaxY, bounds.MaxZ };
            var datum = new double[3];

            // Pick the lower-left intersection of the principal view's length/width
            // extreme envelope edges, and strictly the first or last face along the
            // depth axis (never an interior step face), forming one physical 3D datum.
            datum[horizontalAxis] = transform[horizontalAxis * 3] >= 0
                ? minimum[horizontalAxis] : maximum[horizontalAxis];
            datum[verticalAxis] = transform[verticalAxis * 3 + 1] >= 0
                ? minimum[verticalAxis] : maximum[verticalAxis];
            datum[depthAxis] = GetExtremePlanarFaceStation(source, depthAxis, minimum[depthAxis], maximum[depthAxis]);
            return datum;
        }

        private static double GetExtremePlanarFaceStation(ModelDoc2 source, int axis, double minimum, double maximum)
        {
            PartDoc part = source as PartDoc;
            Array bodies = part?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null) return minimum;
            const double extremeTolMm = 0.05;
            double areaAtMin = 0.0;
            double areaAtMax = 0.0;
            foreach (Body2 body in bodies.OfType<Body2>())
            {
                Array faces = body.GetFaces() as Array;
                if (faces == null) continue;
                foreach (Face2 face in faces.OfType<Face2>())
                {
                    Surface surface = null;
                    try
                    {
                        surface = face.GetSurface() as Surface;
                        if (surface == null || !surface.IsPlane()) continue;
                        Array plane = surface.PlaneParams as Array;
                        if (plane == null || plane.Length < 6) continue;
                        double alignment = Math.Abs(Convert.ToDouble(plane.GetValue(axis), CultureInfo.InvariantCulture));
                        if (alignment < 0.999) continue;
                        double station = Convert.ToDouble(plane.GetValue(axis + 3), CultureInfo.InvariantCulture) * 1000.0;
                        // Strictly compare only the first face (minimum) vs the last face (maximum).
                        if (Math.Abs(station - minimum) <= extremeTolMm)
                            areaAtMin += face.GetArea();
                        else if (Math.Abs(station - maximum) <= extremeTolMm)
                            areaAtMax += face.GetArea();
                    }
                    finally
                    {
                        if (surface != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(surface);
                    }
                }
            }
            return areaAtMax > areaAtMin * 1.05 ? maximum : minimum;
        }

        private sealed class VisibleDrawingPoint
        {
            public Entity Entity;
            public SketchPoint SketchPoint;
            public double X, Y, Z;
            public double SheetX, SheetY;
            public double Coordinate(int axis) { return axis == 0 ? X : axis == 1 ? Y : Z; }
        }

        private static void AddNativeOrdinateDimensions(ModelDoc2 drawingModel, DrawingDoc drawing,
            View view, ModelDoc2 source, MathUtility mathUtility, GeometryInfo bounds, double[] outline,
            double viewWidth, double viewHeight, HashSet<object> excludedEdges, TransitionCache transitions,
            Dictionary<int, List<double>> shoulderStationCache,
            Dictionary<int, List<double>> vertexStationCache, List<double[]> modelVertices,
            double[] sharedDatumMm,
            HashSet<int> overallAxes, HashSet<string> profileStations, List<string> warnings,
            bool suppressPositionDimensions, bool axialOnly, bool isMainView, Action<string> progress, bool useFullProfile,
            CylinderInfo cachedTurningAxis = null, ViewEdgeCache viewEdgeCache = null)
        {
            double[] extents = { bounds.LengthX, bounds.WidthY, bounds.HeightZ };
            double[] mins = { bounds.MinX, bounds.MinY, bounds.MinZ };
            MathTransform modelToView = view.ModelToViewTransform;
            double[] transform = modelToView?.ArrayData as double[];
            if (transform == null || transform.Length < 9)
                throw new InvalidOperationException("The view has no model projection transform.");
            int horizontalAxis = GetProjectedAxis(transform, 0);
            int verticalAxis = GetProjectedAxis(transform, 1);
            if (horizontalAxis < 0 || verticalAxis < 0 || horizontalAxis == verticalAxis)
                throw new InvalidOperationException("The view does not project two distinct part axes.");
            if (!drawing.ActivateView(view.GetName2()))
                throw new InvalidOperationException("SolidWorks could not activate the drawing view.");
            double[] viewPosition = view.Position as double[];
            double[] NormalizeVertex(Array coordinates)
            {
                double[] point = ReadModelPoint(coordinates);
                bool WithinModel(double[] xyz) => Enumerable.Range(0, 3).All(index =>
                    xyz[index] * 1000 >= mins[index] - 0.05 &&
                    xyz[index] * 1000 <= mins[index] + extents[index] + 0.05);
                if (point == null || viewPosition == null || viewPosition.Length < 2 ||
                    (modelVertices == null ? WithinModel(point) : MatchesModelVertex(modelVertices, point))) return point;
                // A drawing vertex can expose its model point with the view's
                // placement added to X and Y. Check both forms against the part.
                var unshifted = new[] { point[0] - viewPosition[0], point[1] - viewPosition[1], point[2] };
                return (modelVertices == null ? WithinModel(unshifted) : MatchesModelVertex(modelVertices, unshifted))
                    ? unshifted : null;
            }
            ReportProgress(progress, 70, view.GetName2() + ": reading shoulder stations");
            List<double> horizontalShoulders;
            if (modelVertices == null || !shoulderStationCache.TryGetValue(horizontalAxis, out horizontalShoulders))
            {
                horizontalShoulders = suppressPositionDimensions && !axialOnly ? new List<double>() :
                    GetPlanarShoulderStations(source, horizontalAxis, mins[horizontalAxis],
                        mins[horizontalAxis] + extents[horizontalAxis], useFullProfile ? null : view, transitions);
                shoulderStationCache[horizontalAxis] = horizontalShoulders;
            }
            List<double> verticalShoulders;
            if (modelVertices == null || !shoulderStationCache.TryGetValue(verticalAxis, out verticalShoulders))
            {
                verticalShoulders = suppressPositionDimensions || axialOnly ? new List<double>() :
                    GetPlanarShoulderStations(source, verticalAxis, mins[verticalAxis],
                        mins[verticalAxis] + extents[verticalAxis], useFullProfile ? null : view, transitions);
                shoulderStationCache[verticalAxis] = verticalShoulders;
            }
            List<double> horizontalStations;
            if (!vertexStationCache.TryGetValue(horizontalAxis, out horizontalStations))
            {
                horizontalStations = modelVertices == null || suppressPositionDimensions
                    ? new List<double>() : GetVertexStations(source, horizontalAxis,
                    mins[horizontalAxis], mins[horizontalAxis] + extents[horizontalAxis],
                    horizontalShoulders, excludedEdges, transitions);
                vertexStationCache[horizontalAxis] = horizontalStations;
            }
            List<double> verticalStations;
            if (!vertexStationCache.TryGetValue(verticalAxis, out verticalStations))
            {
                verticalStations = modelVertices == null || suppressPositionDimensions
                    ? new List<double>() : GetVertexStations(source, verticalAxis,
                    mins[verticalAxis], mins[verticalAxis] + extents[verticalAxis],
                    verticalShoulders, excludedEdges, transitions);
                vertexStationCache[verticalAxis] = verticalStations;
            }
            horizontalStations = new List<double>(horizontalStations);
            verticalStations = new List<double>(verticalStations);
            AddStations(horizontalStations, horizontalShoulders);
            AddStations(verticalStations, verticalShoulders);

            var points = new List<VisibleDrawingPoint>();
            var horizontalEdges = new List<VisibleDrawingPoint>();
            var verticalEdges = new List<VisibleDrawingPoint>();
            var circularEdgePoints = new List<VisibleDrawingPoint>();
            var holeCenterPoints = new List<VisibleDrawingPoint>();
            var visibleVertexPoints = new List<VisibleDrawingPoint>();
            ReportProgress(progress, 71, view.GetName2() + ": reading visible edges");
            ViewEdgeSnapshot snapshot = viewEdgeCache != null
                ? viewEdgeCache.Get(view)
                : ViewEdgeSnapshot.Build(view, transitions);
            Array visibleEdges = snapshot.NonTextEdgesArray;
            ReportProgress(progress, 71, view.GetName2() + ": reading visible vertex coordinates");
            Array visibleVertices = modelVertices == null ? null :
                GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_Vertex);
            // Some drawing views return visible edges but omit their vertices
            // from the vertex query. Recover the model endpoints in that case.
            var vertices = (visibleVertices?.OfType<Vertex>() ?? Enumerable.Empty<Vertex>()).ToList();
            if (vertices.Count == 0 && visibleEdges != null && modelVertices != null)
            {
                ReportProgress(progress, 71, view.GetName2() + ": collecting visible edge endpoints");
                var endpoints = new HashSet<Vertex>();
                foreach (CachedLineEdge line in snapshot.Lines)
                {
                    if (line.StartVertex != null) endpoints.Add(line.StartVertex);
                    if (line.EndVertex != null) endpoints.Add(line.EndVertex);
                }
                foreach (Edge edge in snapshot.OtherEdges)
                {
                    Vertex start = edge.GetStartVertex() as Vertex;
                    Vertex end = edge.GetEndVertex() as Vertex;
                    if (start != null) endpoints.Add(start);
                    if (end != null) endpoints.Add(end);
                }
                vertices.AddRange(endpoints);
            }
            foreach (Vertex vertex in vertices)
            {
                Array xyz = vertex.GetPoint() as Array;
                double[] modelPoint = NormalizeVertex(xyz);
                double[] sheetPoint = ToSheetCoordinatesFast(transform, modelPoint, mathUtility, modelToView);
                if (modelPoint == null || sheetPoint == null) continue;
                var drawingPoint = new VisibleDrawingPoint
                {
                    Entity = (Entity)(object)vertex,
                    X = modelPoint[0] * 1000.0, Y = modelPoint[1] * 1000.0, Z = modelPoint[2] * 1000.0,
                    SheetX = sheetPoint[0] * 1000.0, SheetY = sheetPoint[1] * 1000.0
                };
                visibleVertexPoints.Add(drawingPoint);
                if (!HasExcludedEdge(vertex, excludedEdges, transitions)) points.Add(drawingPoint);
            }
            ReportProgress(progress, 71, view.GetName2() + ": finding dimension targets");
            AddVisibleShoulderPoints(snapshot.CompleteCircles, horizontalShoulders, horizontalAxis, excludedEdges, circularEdgePoints, transitions);
            AddVisibleShoulderPoints(snapshot.CompleteCircles, verticalShoulders, verticalAxis, excludedEdges, circularEdgePoints, transitions);
            // Apply the >30 dense-hole rule (only dimension Ø3 mm hole positions) to ANY view
            // facing a dense hole pattern (including both Main and Back views!).
            bool isDenseFaceOnView = bounds.Holes.Count(h => h != null && IsFaceOnToHole(transform, h)) > 30;
            var ordinateHoles = (isMainView && bounds.Holes.Count(h => h != null) > 30) || isDenseFaceOnView
                ? bounds.Holes.Where(h => h != null && Math.Abs(h.Diameter - 3.0) <= 0.05).ToList()
                : bounds.Holes;
            AddVisibleHoleCenterPoints(snapshot.AllCircles, ordinateHoles, holeCenterPoints);

            if (suppressPositionDimensions)
            {
                // Omit pocket edges and step coordinates, but keep every verified
                // hole center so hole positions remain dimensioned from the datum.
                horizontalStations.Clear();
                verticalStations.Clear();
                points.Clear();
                circularEdgePoints.Clear();
            }
            foreach (HoleInfo bore in ordinateHoles.Where(hole => IsCurvedMouthBore(hole) &&
                IsFaceOnToHole(transform, hole)))
            {
                var centerPoint = CreateCommonOrdinateOrigin(drawingModel, view, visibleVertexPoints,
                    mathUtility, modelToView, new[] { bore.CenterX, bore.CenterY, bore.CenterZ });
                if (centerPoint != null) holeCenterPoints.Add(centerPoint);
            }
            circularEdgePoints.InsertRange(0, holeCenterPoints);
            AddHoleStations(holeCenterPoints, horizontalStations, horizontalAxis, mins[horizontalAxis], extents[horizontalAxis]);
            AddHoleStations(holeCenterPoints, verticalStations, verticalAxis, mins[verticalAxis], extents[verticalAxis]);

            VisibleDrawingPoint origin = CreateCommonOrdinateOrigin(drawingModel, view,
                visibleVertexPoints, mathUtility, modelToView, sharedDatumMm);
            if (origin == null)
            {
                warnings.Add(view.GetName2() + ": could not project the shared datum selected on the largest view.");
                return;
            }

            AddVisibleStationEdges(snapshot.Lines, horizontalStations, horizontalAxis, excludedEdges, horizontalEdges, NormalizeVertex, transitions);
            AddVisibleStationEdges(snapshot.Lines, verticalStations, verticalAxis, excludedEdges, verticalEdges, NormalizeVertex, transitions);
            double horizontalEnd = OppositeEnvelope(origin, horizontalAxis, mins, extents);
            double verticalEnd = OppositeEnvelope(origin, verticalAxis, mins, extents);
            if (axialOnly)
            {
                CylinderInfo axis = cachedTurningAxis ?? FindTurningAxis(bounds);
                double sign = new[] { axis.DirectionX, axis.DirectionY, axis.DirectionZ }[horizontalAxis];
                double centerStation = sharedDatumMm[horizontalAxis];
                double modelOrigin = new[] { axis.OriginX, axis.OriginY, axis.OriginZ }[horizontalAxis];
                foreach (CylinderInfo cylinder in bounds.Cylinders.Where(c =>
                    c.IsExteriorCylinder && c.HasAxialExtent && SameCylinderAxisLine(axis, c)))
                {
                    double direction = new[] { cylinder.DirectionX, cylinder.DirectionY, cylinder.DirectionZ }[horizontalAxis];
                    double offset = new[] { cylinder.OriginX, cylinder.OriginY, cylinder.OriginZ }[horizontalAxis];
                    foreach (double station in new[] { cylinder.AxialStartMm, cylinder.AxialEndMm })
                    {
                        double coordinate = offset + station * direction;
                        if (coordinate > mins[horizontalAxis] + 0.05 &&
                            coordinate < mins[horizontalAxis] + extents[horizontalAxis] - 0.05 &&
                            horizontalShoulders.Any(shoulder => Math.Abs(shoulder - coordinate) <= 0.05) &&
                            !horizontalStations.Any(existing => Math.Abs(existing - coordinate) <= 0.05))
                            horizontalStations.Add(coordinate);
                    }
                }
                foreach (double station in horizontalStations.Concat(new[] { horizontalEnd }).Distinct())
                {
                    if (Math.Abs(station - centerStation) <= 0.05 ||
                        holeCenterPoints.Any(point => Math.Abs(point.Coordinate(horizontalAxis) - station) <= 0.05)) continue;
                    var target = (double[])sharedDatumMm.Clone();
                    target[horizontalAxis] = station;
                    VisibleDrawingPoint projected = CreateCommonOrdinateOrigin(drawingModel, view,
                        visibleVertexPoints, mathUtility, modelToView, target);
                    if (projected != null) points.Add(projected);
                }
            }
            AddVisibleExtremeStationEdges(snapshot.Lines, horizontalEnd, horizontalAxis, horizontalEdges, NormalizeVertex, transitions);
            AddVisibleExtremeStationEdges(snapshot.Lines, verticalEnd, verticalAxis, verticalEdges, NormalizeVertex, transitions);
            AddVisibleExtremeCircleEdges(snapshot.CompleteCircles, horizontalEnd, horizontalAxis, horizontalEdges);
            AddVisibleExtremeCircleEdges(snapshot.CompleteCircles, verticalEnd, verticalAxis, verticalEdges);

            VisibleDrawingPoint CreateExtremeFallbackPoint(int axisIndex, double extremeStation)
            {
                var target = (double[])sharedDatumMm.Clone();
                target[axisIndex] = extremeStation;
                try
                {
                    return CreateCommonOrdinateOrigin(drawingModel, view, visibleVertexPoints, mathUtility, modelToView, target);
                }
                catch
                {
                    return null;
                }
            }

            double gap = Math.Max(0.006, Math.Max(viewWidth, viewHeight) * 0.10);
            ReportProgress(progress, 72, view.GetName2() + ": placing ordinate dimensions");
            AddOrdinateSet(drawingModel, view, origin, points, horizontalEdges, circularEdgePoints, visibleVertexPoints,
                horizontalStations, horizontalAxis, horizontalEnd, swAddOrdinateDims_e.swHorizontalOrdinate,
                origin.SheetX / 1000.0, outline[1] - gap, overallAxes, profileStations, warnings, transitions,
                () => CreateExtremeFallbackPoint(horizontalAxis, horizontalEnd));
            if (!axialOnly) AddOrdinateSet(drawingModel, view, origin, points, verticalEdges, circularEdgePoints, visibleVertexPoints,
                verticalStations, verticalAxis, verticalEnd, swAddOrdinateDims_e.swVerticalOrdinate,
                outline[2] + gap, origin.SheetY / 1000.0, overallAxes, profileStations, warnings, transitions,
                () => CreateExtremeFallbackPoint(verticalAxis, verticalEnd));
            RemoveDuplicateOrdinateDimensions(drawingModel, view, warnings);
            if (ViewDimensions(view).Any(IsOrdinateDimension) && !ShowOrdinateZero(view))
                warnings.Add(view.GetName2() + ": no native zero ordinate was found after inserting dimensions.");
        }

        private static void RemoveDuplicateOrdinateDimensions(ModelDoc2 model, View view, List<string> warnings)
        {
            const double toleranceMeters = 0.00005;
            // Single-pass: collect all duplicates first, then delete in one batch.
            // The old approach rescanned (view.GetDisplayDimensionCount) after each delete → O(n²).
            var kept = new Dictionary<int, List<double>>();
            var toDelete = new List<DisplayDimension>();
            foreach (DisplayDimension display in ViewDimensions(view))
            {
                int type = display.Type2;
                if (type != (int)swDimensionType_e.swHorOrdinateDimension &&
                    type != (int)swDimensionType_e.swVertOrdinateDimension) continue;
                var dimension = display.GetDimension2(0);
                if (dimension == null || Math.Abs(dimension.SystemValue) <= 1e-7) continue;
                double value = dimension.SystemValue;
                if (!kept.TryGetValue(type, out var values))
                    kept[type] = values = new List<double>();
                if (values.Any(existing => Math.Abs(existing - value) <= toleranceMeters))
                    toDelete.Add(display);
                else
                    values.Add(value);
            }
            foreach (DisplayDimension duplicate in toDelete)
            {
                model.ClearSelection2(true);
                var annotation = duplicate.GetAnnotation() as Annotation;
                if (annotation?.Select3(false, null) != true || !model.Extension.DeleteSelection2(0))
                {
                    warnings.Add(view.GetName2() + ": could not remove a duplicate ordinate.");
                    break;
                }
            }
            model.ClearSelection2(true);
        }

        private static bool ShowOrdinateZero(View view)
        {
            bool found = false;
            foreach (DisplayDimension display in ViewDimensions(view))
            {
                if (!IsOrdinateDimension(display)) continue;
                Dimension dimension = display.GetDimension2(0);
                if (dimension == null || Math.Abs(dimension.SystemValue) > 0.0000001) continue;
                Annotation annotation = display.GetAnnotation() as Annotation;
                if (annotation == null) continue;
                annotation.Visible = (int)swAnnotationVisibilityState_e.swAnnotationVisible;
                found = true;
            }
            return found;
        }

        private static Array GetVisiblePartEntities(View view, swViewEntityType_e entityType)
        {
            Array entities = view.GetVisibleEntities2(null, (int)entityType) as Array;
            if (entities != null && entities.Length > 0) return entities;
            Component2 component = view.RootDrawingComponent?.Component;
            return component == null ? entities : view.GetVisibleEntities2(component, (int)entityType) as Array;
        }

        private static List<double[]> GetModelVertexCoordinates(ModelDoc2 source)
        {
            var coordinates = new List<double[]>();
            var part = source as PartDoc;
            Array bodies = part?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null) return coordinates;
            foreach (Body2 body in bodies.OfType<Body2>())
            {
                Array edges = body.GetEdges() as Array;
                if (edges == null) continue;
                var seen = new HashSet<Vertex>();
                foreach (Edge edge in edges.OfType<Edge>())
                {
                    foreach (Vertex vertex in new[] { edge.GetStartVertex() as Vertex, edge.GetEndVertex() as Vertex })
                    {
                        if (vertex == null || !seen.Add(vertex)) continue;
                        double[] point = ReadModelPoint(vertex.GetPoint() as Array);
                        if (point != null) coordinates.Add(point);
                    }
                }
            }
            return coordinates;
        }

        private static bool MatchesModelVertex(List<double[]> vertices, double[] point)
        {
            const double tolerance = 0.000001;
            return vertices.Any(vertex => Math.Abs(vertex[0] - point[0]) <= tolerance &&
                Math.Abs(vertex[1] - point[1]) <= tolerance && Math.Abs(vertex[2] - point[2]) <= tolerance);
        }

        private static double OppositeEnvelope(VisibleDrawingPoint origin, int axis, double[] mins, double[] extents)
        {
            double maximum = mins[axis] + extents[axis];
            return Math.Abs(origin.Coordinate(axis) - mins[axis]) < Math.Abs(origin.Coordinate(axis) - maximum)
                ? maximum : mins[axis];
        }

        private static void SetExactOrdinateExtents(ModelDoc2 source, GeometryInfo bounds)
        {
            PartDoc part = source as PartDoc;
            Array bodies = part?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null || bodies.Length == 0) return;
            var low = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var high = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
            foreach (object item in bodies)
            {
                Body2 body = item as Body2;
                if (body == null) return;
                for (int axis = 0; axis < 3; axis++)
                {
                    double x = axis == 0 ? 1 : 0;
                    double y = axis == 1 ? 1 : 0;
                    double z = axis == 2 ? 1 : 0;
                    double px, py, pz;
                    if (!body.GetExtremePoint(-x, -y, -z, out px, out py, out pz)) return;
                    low[axis] = Math.Min(low[axis], 1000 * (x * px + y * py + z * pz));
                    if (!body.GetExtremePoint(x, y, z, out px, out py, out pz)) return;
                    high[axis] = Math.Max(high[axis], 1000 * (x * px + y * py + z * pz));
                }
            }
            bounds.MinX = low[0];
            bounds.MinY = low[1];
            bounds.MinZ = low[2];
            bounds.LengthX = high[0] - low[0];
            bounds.WidthY = high[1] - low[1];
            bounds.HeightZ = high[2] - low[2];
        }

        private static HashSet<object> GetExcludedFeatureEdges(GeometryInfo geometry)
        {
            var excluded = new HashSet<object>();
            try
            {
                foreach (ChamferInfo feature in geometry.Chamfers)
                    if (feature.TargetEdges != null)
                        foreach (object edge in feature.TargetEdges) if (edge != null) excluded.Add(edge);
                foreach (FilletInfo feature in geometry.Fillets)
                    if (feature.TargetEdges != null)
                        foreach (object edge in feature.TargetEdges) if (edge != null) excluded.Add(edge);
            }
            catch { }

            return excluded;
        }

        private sealed class DetectedTextGeometry
        {
            public HashSet<Face2> Faces = new HashSet<Face2>();
            public HashSet<Edge> KnownEdges = new HashSet<Edge>();
            public Dictionary<Face2, double[]> FaceBoxesMeters = new Dictionary<Face2, double[]>();
        }

        private static DetectedTextGeometry FindSketchTextExtrusionFaces(ModelDoc2 source)
        {
            var result = new DetectedTextGeometry();
            var visited = new HashSet<Feature>();
            for (Feature feature = source?.FirstFeature() as Feature;
                feature != null && visited.Add(feature); feature = feature.GetNextFeature() as Feature)
            {
                string type = feature.GetTypeName2();
                if (type != "Boss" && type != "BossThin" && type != "Cut" && type != "CutThin" && type != "Extrusion")
                    continue;
                var children = new HashSet<Feature>();
                for (Feature child = feature.GetFirstSubFeature() as Feature;
                    child != null && children.Add(child); child = child.GetNextSubFeature() as Feature)
                {
                    if (!(child.GetSpecificFeature2() is Sketch sketch) ||
                        !(sketch.GetSketchTextSegments() is Array text) || text.Length == 0) continue;
                    // A mixed sketch can contain manufacturing profiles as well as lettering.
                    if (sketch.GetSketchSegments() is Array segments && segments.OfType<SketchSegment>()
                        .Any(segment => !segment.ConstructionGeometry)) continue;
                    if (feature.GetFaces() is Array featureFaces)
                        foreach (Face2 face in featureFaces.OfType<Face2>()) result.Faces.Add(face);
                    break;
                }
            }
            // Imported STEP/neutral solids (and mixed sketches) have no pure SketchText feature
            // history. Detect shallow embossed/engraved lettering directly from the B-rep topology.
            if (result.Faces.Count == 0) FindImportedTextExtrusionFaces(source, result);
            return result;
        }

        private static void FindImportedTextExtrusionFaces(ModelDoc2 source, DetectedTextGeometry result)
        {
            PartDoc part = source as PartDoc;
            Array bodies = part?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null || bodies.Length == 0) return;

            // Single pass over solid faces: collect principal planar faces by station and
            // shallow swept/extruded spline walls (SURFACE_OF_LINEAR_EXTRUSION from TrueType text).
            // Defer face.GetArea() lazily so we don't call GetArea() on hundreds of unrelated planes.
            var splineWalls = new List<Tuple<Face2, double[]>>(); // (face, boxMm[6])
            var planarByAxis = new List<Tuple<Face2, double>>[3]; // (face, stationMm)
            for (int a = 0; a < 3; a++) planarByAxis[a] = new List<Tuple<Face2, double>>();
            var areaCacheMm2 = new Dictionary<Face2, double>();
            double GetAreaMm2(Face2 f)
            {
                if (!areaCacheMm2.TryGetValue(f, out double a))
                    areaCacheMm2[f] = a = f.GetArea() * 1e6;
                return a;
            }
            double[] GetBoxM(Face2 f)
            {
                if (!result.FaceBoxesMeters.TryGetValue(f, out double[] raw))
                {
                    raw = f.GetBox() as double[];
                    result.FaceBoxesMeters[f] = raw;
                }
                return raw;
            }

            foreach (Body2 body in bodies.OfType<Body2>())
            {
                Array bodyFaces = body.GetFaces() as Array;
                if (bodyFaces == null) continue;
                foreach (Face2 face in bodyFaces.OfType<Face2>())
                {
                    Surface surface = null;
                    try
                    {
                        surface = face.GetSurface() as Surface;
                        if (surface == null) continue;
                        if (surface.IsPlane())
                        {
                            Array plane = surface.PlaneParams as Array;
                            if (plane == null || plane.Length < 6) continue;
                            double nx = Math.Abs(Convert.ToDouble(plane.GetValue(0), CultureInfo.InvariantCulture));
                            double ny = Math.Abs(Convert.ToDouble(plane.GetValue(1), CultureInfo.InvariantCulture));
                            double nz = Math.Abs(Convert.ToDouble(plane.GetValue(2), CultureInfo.InvariantCulture));
                            int axis = nx >= 0.999 ? 0 : ny >= 0.999 ? 1 : nz >= 0.999 ? 2 : -1;
                            if (axis < 0) continue;
                            double stationMm = Convert.ToDouble(plane.GetValue(axis + 3), CultureInfo.InvariantCulture) * 1000.0;
                            planarByAxis[axis].Add(Tuple.Create(face, stationMm));
                        }
                        else if (!surface.IsCylinder() && !surface.IsCone() && !surface.IsTorus() && !surface.IsSphere())
                        {
                            double[] rawBox = GetBoxM(face);
                            if (rawBox == null || rawBox.Length < 6) continue;
                            double[] boxMm =
                            {
                                rawBox[0] * 1000.0, rawBox[1] * 1000.0, rawBox[2] * 1000.0,
                                rawBox[3] * 1000.0, rawBox[4] * 1000.0, rawBox[5] * 1000.0
                            };
                            double dx = boxMm[3] - boxMm[0], dy = boxMm[4] - boxMm[1], dz = boxMm[5] - boxMm[2];
                            double minSpan = Math.Min(dx, Math.Min(dy, dz));
                            double maxSpan = Math.Max(dx, Math.Max(dy, dz));
                            if (minSpan >= 0.02 && minSpan <= 3.0 && maxSpan <= 80.0)
                                splineWalls.Add(Tuple.Create(face, boxMm));
                        }
                    }
                    finally
                    {
                        if (surface != null) { try { Marshal.ReleaseComObject(surface); } catch { } }
                    }
                }
            }

            // Identify shallow text extrusion bands: (axis, bandMinMm, bandMaxMm, capStationMm).
            var textBands = new List<Tuple<int, double, double, double>>();
            var bandKeys = new HashSet<string>(StringComparer.Ordinal);

            void TryRegisterBand(int axis, double minMm, double maxMm)
            {
                double depth = maxMm - minMm;
                if (depth < 0.02 || depth > 3.0) return;
                var atMin = planarByAxis[axis].Where(p => Math.Abs(p.Item2 - minMm) <= 0.12).ToList();
                var atMax = planarByAxis[axis].Where(p => Math.Abs(p.Item2 - maxMm) <= 0.12).ToList();
                if (atMin.Count == 0 && atMax.Count == 0) return;

                double maxAreaMin = atMin.Count == 0 ? 0.0 : atMin.Max(p => GetAreaMm2(p.Item1));
                double maxAreaMax = atMax.Count == 0 ? 0.0 : atMax.Max(p => GetAreaMm2(p.Item1));
                int smallMin = atMin.Count(p => GetAreaMm2(p.Item1) <= 1500.0);
                int smallMax = atMax.Count(p => GetAreaMm2(p.Item1) <= 1500.0);

                double capStation;
                if (smallMin > 0 && (maxAreaMax > maxAreaMin * 1.5 || smallMin > smallMax))
                    capStation = minMm;
                else if (smallMax > 0 && (maxAreaMin > maxAreaMax * 1.5 || smallMax > smallMin))
                    capStation = maxMm;
                else if (smallMin > 0)
                    capStation = minMm;
                else if (smallMax > 0)
                    capStation = maxMm;
                else
                    return;

                string key = string.Format(CultureInfo.InvariantCulture, "{0}:{1:F1}:{2:F1}:{3:F1}",
                    axis, minMm, maxMm, capStation);
                if (bandKeys.Add(key))
                    textBands.Add(Tuple.Create(axis, minMm, maxMm, capStation));
            }

            // Signal 1 (highest confidence): >= 2 extruded spline walls sharing the exact same shallow
            // [min, max] band along a principal axis (covers every TrueType font label).
            if (splineWalls.Count >= 2)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    var grouped = new Dictionary<Tuple<int, int>, List<Tuple<double, double>>>();
                    foreach (var wall in splineWalls)
                    {
                        double lo = wall.Item2[axis], hi = wall.Item2[axis + 3];
                        double span = hi - lo;
                        if (span < 0.02 || span > 3.0) continue;
                        var key = Tuple.Create((int)Math.Round(lo * 10.0), (int)Math.Round(hi * 10.0));
                        List<Tuple<double, double>> list;
                        if (!grouped.TryGetValue(key, out list))
                            grouped[key] = list = new List<Tuple<double, double>>();
                        list.Add(Tuple.Create(lo, hi));
                    }
                    foreach (var kv in grouped)
                    {
                        if (kv.Value.Count < 2) continue;
                        double avgLo = kv.Value.Average(x => x.Item1);
                        double avgHi = kv.Value.Average(x => x.Item2);
                        TryRegisterBand(axis, avgLo, avgHi);
                    }
                }
            }

            // Signal 2 (pure straight-stroke text fallback, e.g. "MAX", "INLET", "A1"):
            // Only needed if Signal 1 found no bands on that axis.
            for (int axis = 0; axis < 3; axis++)
            {
                if (textBands.Any(b => b.Item1 == axis)) continue;
                var groups = planarByAxis[axis]
                    .GroupBy(p => (int)Math.Round(p.Item2 * 10.0))
                    .Where(g => g.Count() >= 4)
                    .ToList();
                if (groups.Count == 0) continue;
                var allGroups = planarByAxis[axis].GroupBy(p => (int)Math.Round(p.Item2 * 10.0)).ToList();
                foreach (var g in groups)
                {
                    var smallFaces = g.Where(p => GetAreaMm2(p.Item1) <= 500.0).ToList();
                    if (smallFaces.Count < 4) continue;
                    double capStation = smallFaces.Average(p => p.Item2);
                    double maxSmallArea = smallFaces.Max(p => GetAreaMm2(p.Item1));
                    foreach (var hostGroup in allGroups)
                    {
                        if (hostGroup.Key == g.Key) continue;
                        double hostStation = hostGroup.Average(p => p.Item2);
                        double depth = Math.Abs(hostStation - capStation);
                        if (depth < 0.05 || depth > 2.0) continue;
                        double hostMaxArea = hostGroup.Max(p => GetAreaMm2(p.Item1));
                        if (hostMaxArea >= Math.Max(500.0, maxSmallArea * 4.0))
                            TryRegisterBand(axis, Math.Min(capStation, hostStation), Math.Max(capStation, hostStation));
                    }
                }
            }

            if (textBands.Count == 0) return;

            foreach (var band in textBands)
            {
                int axis = band.Item1;
                double minM = (band.Item2 - 0.15) / 1000.0;
                double maxM = (band.Item3 + 0.15) / 1000.0;
                double capStation = band.Item4;

                foreach (var wall in splineWalls)
                {
                    if (wall.Item2[axis] >= band.Item2 - 0.15 && wall.Item2[axis + 3] <= band.Item3 + 0.15)
                        result.Faces.Add(wall.Item1);
                }

                foreach (var planar in planarByAxis[axis])
                {
                    if (Math.Abs(planar.Item2 - capStation) > 0.15 || GetAreaMm2(planar.Item1) > 1500.0) continue;
                    Face2 cap = planar.Item1;
                    double[] capBox = GetBoxM(cap);
                    if (capBox == null || capBox.Length < 6) continue;
                    double span1 = (capBox[(axis + 1) % 3 + 3] - capBox[(axis + 1) % 3]) * 1000.0;
                    double span2 = (capBox[(axis + 2) % 3 + 3] - capBox[(axis + 2) % 3]) * 1000.0;
                    if (span1 > 80.0 || span2 > 80.0) continue;

                    Array capEdges = cap.GetEdges() as Array;
                    if (capEdges == null || capEdges.Length == 0) continue;
                    var walls = new HashSet<Face2>();
                    var capEdgeList = new List<Edge>(capEdges.Length);
                    bool allWallsShallow = true;
                    foreach (Edge edge in capEdges.OfType<Edge>())
                    {
                        capEdgeList.Add(edge);
                        Array adj = edge.GetTwoAdjacentFaces2() as Array;
                        if (adj == null) continue;
                        foreach (Face2 neighbor in adj.OfType<Face2>())
                        {
                            if (object.Equals(neighbor, cap) || walls.Contains(neighbor)) continue;
                            double[] nBox = GetBoxM(neighbor);
                            if (nBox == null || nBox.Length < 6 || nBox[axis] < minM || nBox[axis + 3] > maxM)
                            {
                                allWallsShallow = false;
                                break;
                            }
                            walls.Add(neighbor);
                        }
                        if (!allWallsShallow) break;
                    }
                    if (allWallsShallow && walls.Count > 0)
                    {
                        result.Faces.Add(cap);
                        foreach (Edge e in capEdgeList) result.KnownEdges.Add(e);
                        foreach (Face2 wall in walls) result.Faces.Add(wall);
                    }
                }
            }
        }

        private sealed class TransitionCache
        {
            private readonly HashSet<Face2> textFaces;
            private readonly HashSet<Edge> precomputedTextEdges = new HashSet<Edge>();
            private readonly List<double[]> textFaceBoxes = new List<double[]>();
            private readonly double[] textUnionBox;
            private readonly Dictionary<Face2, bool> faceIsTextCache = new Dictionary<Face2, bool>();
            private readonly Dictionary<Edge, bool> textEdges = new Dictionary<Edge, bool>();

            public int TextFaceCount => textFaces.Count;
            public int TextEdgeCount => precomputedTextEdges.Count;

            public TransitionCache(DetectedTextGeometry detected)
            {
                this.textFaces = detected?.Faces ?? new HashSet<Face2>();
                if (this.textFaces.Count == 0) return;

                if (detected.KnownEdges != null)
                    foreach (Edge e in detected.KnownEdges) precomputedTextEdges.Add(e);

                double ux0 = double.PositiveInfinity, uy0 = double.PositiveInfinity, uz0 = double.PositiveInfinity;
                double ux1 = double.NegativeInfinity, uy1 = double.NegativeInfinity, uz1 = double.NegativeInfinity;
                foreach (Face2 face in this.textFaces)
                {
                    if (face == null) continue;
                    faceIsTextCache[face] = true;
                    // Reuse already-queried GetBox() results — avoids 390+ redundant COM calls!
                    double[] box = null;
                    if (detected.FaceBoxesMeters == null || !detected.FaceBoxesMeters.TryGetValue(face, out box))
                        box = face.GetBox() as double[];
                    if (box != null && box.Length >= 6)
                    {
                        textFaceBoxes.Add(box);
                        if (box[0] < ux0) ux0 = box[0];
                        if (box[1] < uy0) uy0 = box[1];
                        if (box[2] < uz0) uz0 = box[2];
                        if (box[3] > ux1) ux1 = box[3];
                        if (box[4] > uy1) uy1 = box[4];
                        if (box[5] > uz1) uz1 = box[5];
                    }
                }
                if (textFaceBoxes.Count > 0)
                    textUnionBox = new[] { ux0 - 0.0002, uy0 - 0.0002, uz0 - 0.0002, ux1 + 0.0002, uy1 + 0.0002, uz1 + 0.0002 };
            }

            public bool IsTextFace(Face2 face)
            {
                if (face == null || textFaces.Count == 0) return false;
                if (faceIsTextCache.TryGetValue(face, out bool cached)) return cached;
                if (textFaces.Contains(face))
                {
                    faceIsTextCache[face] = true;
                    return true;
                }
                // RCW-independent geometric fallback: drawing view faces can wrap the same
                // model face with a different COM identity than Body2.GetFaces().
                bool matched = false;
                if (textUnionBox != null)
                {
                    double[] box = face.GetBox() as double[];
                    if (box != null && box.Length >= 6 &&
                        box[3] >= textUnionBox[0] && box[0] <= textUnionBox[3] &&
                        box[4] >= textUnionBox[1] && box[1] <= textUnionBox[4] &&
                        box[5] >= textUnionBox[2] && box[2] <= textUnionBox[5])
                    {
                        const double tolM = 0.00005; // 0.05 mm
                        for (int i = 0; i < textFaceBoxes.Count; i++)
                        {
                            double[] t = textFaceBoxes[i];
                            if (Math.Abs(box[0] - t[0]) <= tolM && Math.Abs(box[1] - t[1]) <= tolM &&
                                Math.Abs(box[2] - t[2]) <= tolM && Math.Abs(box[3] - t[3]) <= tolM &&
                                Math.Abs(box[4] - t[4]) <= tolM && Math.Abs(box[5] - t[5]) <= tolM)
                            {
                                matched = true;
                                break;
                            }
                        }
                    }
                }
                faceIsTextCache[face] = matched;
                return matched;
            }

            public bool IsTextEdge(Edge edge)
            {
                if (edge == null || textFaces.Count == 0) return false;
                if (precomputedTextEdges.Contains(edge)) return true;
                if (textEdges.TryGetValue(edge, out bool isText)) return isText;
                var adjacent = edge.GetTwoAdjacentFaces2() as Array;
                isText = adjacent != null && adjacent.OfType<Face2>().Any(IsTextFace);
                textEdges.Add(edge, isText);
                return isText;
            }

            private readonly Dictionary<Face2, int> faces = new Dictionary<Face2, int>();
            private readonly Dictionary<Face2, int> principalAxes = new Dictionary<Face2, int>();
            private readonly Dictionary<Edge, int> edges = new Dictionary<Edge, int>();

            public int FaceKind(Face2 face)
            {
                int kind;
                if (faces.TryGetValue(face, out kind)) return kind;
                Surface surface = face.GetSurface() as Surface;
                if (surface != null)
                {
                    bool planar = surface.IsPlane();
                    if ((!planar || PrincipalAxis(face) < 0) && HasTwoPrincipalPlanarNeighbors(face))
                        kind = planar ? 1 : 2;
                }
                faces.Add(face, kind);
                return kind;
            }

            public bool IsEdge(Edge edge, bool blendOnly = false)
            {
                if (edge == null) return false;
                if (IsTextEdge(edge)) return true;
                int kind;
                if (!edges.TryGetValue(edge, out kind))
                {
                    Array adjacent = edge.GetTwoAdjacentFaces2() as Array;
                    if (adjacent != null)
                        foreach (Face2 face in adjacent.OfType<Face2>()) kind |= FaceKind(face);
                    edges.Add(edge, kind);
                }
                return blendOnly ? (kind & 2) != 0 : kind != 0;
            }

            private int PrincipalAxis(Face2 face)
            {
                int axis;
                if (principalAxes.TryGetValue(face, out axis)) return axis;
                axis = GetPrincipalAxisForPlane(face.GetSurface() as Surface);
                principalAxes.Add(face, axis);
                return axis;
            }

            private bool HasTwoPrincipalPlanarNeighbors(Face2 face)
            {
                int firstAxis = -1;
                Array boundaries = face.GetEdges() as Array;
                if (boundaries == null) return false;
                foreach (Edge edge in boundaries.OfType<Edge>())
                {
                    Array adjacent = edge.GetTwoAdjacentFaces2() as Array;
                    if (adjacent == null) continue;
                    foreach (Face2 neighbor in adjacent.OfType<Face2>())
                    {
                        if (face.Equals(neighbor)) continue;
                        int axis = PrincipalAxis(neighbor);
                        if (axis < 0) continue;
                        if (firstAxis >= 0 && firstAxis != axis) return true;
                        firstAxis = axis;
                    }
                }
                return false;
            }
        }

        private sealed class CachedLineEdge
        {
            public Edge Edge;
            public Vertex StartVertex;
            public Vertex EndVertex;
            public double[] StartPointM;
            public double[] EndPointM;
        }

        private sealed class CachedCircleEdge
        {
            public Edge Edge;
            public double CenterX, CenterY, CenterZ; // mm
            public double AxisX, AxisY, AxisZ;
            public double RadiusMm;
            public double SweepRadians;
            public bool IsComplete;
            public bool IsSemicircle;
            public bool IsPartial;
        }

        private sealed class ViewEdgeSnapshot
        {
            public Array RawEdges;
            public Edge[] NonTextEdgesArray;
            public List<CachedLineEdge> Lines = new List<CachedLineEdge>();
            public List<CachedCircleEdge> AllCircles = new List<CachedCircleEdge>();
            public List<CachedCircleEdge> CompleteCircles = new List<CachedCircleEdge>();
            public List<CachedCircleEdge> Semicircles = new List<CachedCircleEdge>();
            public List<CachedCircleEdge> PartialCircles = new List<CachedCircleEdge>();
            public List<Edge> OtherEdges = new List<Edge>();

            public static ViewEdgeSnapshot Build(View view, TransitionCache transitions)
            {
                var snapshot = new ViewEdgeSnapshot();
                if (view == null)
                {
                    snapshot.NonTextEdgesArray = new Edge[0];
                    return snapshot;
                }
                Array raw = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_Edge);
                snapshot.RawEdges = raw;
                if (raw == null || raw.Length == 0)
                {
                    snapshot.NonTextEdgesArray = new Edge[0];
                    return snapshot;
                }

                var nonText = new List<Edge>(raw.Length);
                foreach (object edgeObject in raw)
                {
                    Edge edge = edgeObject as Edge;
                    if (edge == null) continue;
                    // Fast O(1) exclusion of embossed/engraved text edges BEFORE calling GetCurve()!
                    // Prevents dimensioning onto letters AND skips thousands of wasted COM calls.
                    if (transitions != null && transitions.IsTextEdge(edge)) continue;
                    nonText.Add(edge);

                    Curve curve = null;
                    try
                    {
                        curve = edge.GetCurve() as Curve;
                        if (curve == null)
                        {
                            snapshot.OtherEdges.Add(edge);
                            continue;
                        }
                        if (curve.IsLine())
                        {
                            Vertex startV = edge.GetStartVertex() as Vertex;
                            Vertex endV = edge.GetEndVertex() as Vertex;
                            double[] startPt = ReadModelPoint(startV?.GetPoint() as Array);
                            double[] endPt = ReadModelPoint(endV?.GetPoint() as Array);
                            snapshot.Lines.Add(new CachedLineEdge
                            {
                                Edge = edge,
                                StartVertex = startV,
                                EndVertex = endV,
                                StartPointM = startPt,
                                EndPointM = endPt
                            });
                        }
                        else if (curve.IsCircle())
                        {
                            Array circle = curve.CircleParams as Array;
                            if (circle == null || circle.Length < 7)
                            {
                                snapshot.OtherEdges.Add(edge);
                                continue;
                            }
                            var trim = edge.GetCurveParams3();
                            double sweep = trim == null ? 0.0 : Math.Abs(trim.UMaxValue - trim.UMinValue);
                            var entry = new CachedCircleEdge
                            {
                                Edge = edge,
                                CenterX = Convert.ToDouble(circle.GetValue(0), CultureInfo.InvariantCulture) * 1000.0,
                                CenterY = Convert.ToDouble(circle.GetValue(1), CultureInfo.InvariantCulture) * 1000.0,
                                CenterZ = Convert.ToDouble(circle.GetValue(2), CultureInfo.InvariantCulture) * 1000.0,
                                AxisX = Convert.ToDouble(circle.GetValue(3), CultureInfo.InvariantCulture),
                                AxisY = Convert.ToDouble(circle.GetValue(4), CultureInfo.InvariantCulture),
                                AxisZ = Convert.ToDouble(circle.GetValue(5), CultureInfo.InvariantCulture),
                                RadiusMm = Convert.ToDouble(circle.GetValue(6), CultureInfo.InvariantCulture) * 1000.0,
                                SweepRadians = sweep,
                                IsComplete = trim != null && sweep >= 2.0 * Math.PI - 0.0001,
                                IsSemicircle = trim != null && Math.Abs(sweep - Math.PI) <= 0.08,
                                IsPartial = trim != null && sweep >= 0.05 && sweep < 2.0 * Math.PI - 0.05
                            };
                            snapshot.AllCircles.Add(entry);
                            if (entry.IsComplete) snapshot.CompleteCircles.Add(entry);
                            if (entry.IsSemicircle) snapshot.Semicircles.Add(entry);
                            if (entry.IsPartial) snapshot.PartialCircles.Add(entry);
                        }
                        else
                        {
                            snapshot.OtherEdges.Add(edge);
                        }
                    }
                    finally
                    {
                        if (curve != null)
                        {
                            try { Marshal.ReleaseComObject(curve); } catch { }
                        }
                    }
                }
                snapshot.NonTextEdgesArray = nonText.ToArray();
                return snapshot;
            }
        }

        private sealed class ViewEdgeCache
        {
            private readonly TransitionCache transitions;
            private readonly Dictionary<string, ViewEdgeSnapshot> snapshots =
                new Dictionary<string, ViewEdgeSnapshot>(StringComparer.Ordinal);

            public ViewEdgeCache(TransitionCache transitions)
            {
                this.transitions = transitions;
            }

            public ViewEdgeSnapshot Get(View view)
            {
                if (view == null) return new ViewEdgeSnapshot { NonTextEdgesArray = new Edge[0] };
                string key = view.GetName2() ?? string.Empty;
                ViewEdgeSnapshot snapshot;
                if (!snapshots.TryGetValue(key, out snapshot))
                {
                    snapshot = ViewEdgeSnapshot.Build(view, transitions);
                    snapshots[key] = snapshot;
                }
                return snapshot;
            }

            public void Invalidate(string viewName)
            {
                if (!string.IsNullOrEmpty(viewName)) snapshots.Remove(viewName);
            }
        }

        private static bool IsCompleteCircle(Edge edge)
        {
            var parameters = edge.GetCurveParams3();
            return parameters != null && parameters.UMaxValue - parameters.UMinValue >= 2 * Math.PI - 0.0001;
        }

        private static int GetPrincipalAxisForPlane(Surface surface)
        {
            Array plane = surface == null || !surface.IsPlane() ? null : surface.PlaneParams as Array;
            if (plane == null || plane.Length < 6) return -1;
            double[] normal = new double[3];
            for (int i = 0; i < 3; i++)
                normal[i] = Math.Abs(Convert.ToDouble(plane.GetValue(i), CultureInfo.InvariantCulture));
            int axis = normal[0] >= normal[1] && normal[0] >= normal[2] ? 0 :
                normal[1] >= normal[2] ? 1 : 2;
            return normal[axis] >= 0.985 && Enumerable.Range(0, 3)
                .Where(index => index != axis).All(index => normal[index] <= 0.15) ? axis : -1;
        }

        private static bool HasExcludedEdge(Vertex vertex, HashSet<object> excluded, TransitionCache transitions)
        {
            Array edges = vertex.GetEdges() as Array;
            if (edges == null || edges.Length == 0) return false;
            // Do not dimension to a vertex that terminates a chamfer or blend.
            foreach (object edge in edges) if (excluded.Contains(edge) || transitions.IsEdge(edge as Edge)) return true;
            return false;
        }

        private static bool VertexTouchesBlend(Vertex vertex, TransitionCache transitions)
        {
            Array edges = vertex.GetEdges() as Array;
            return edges != null && edges.OfType<Edge>().Any(edge => transitions.IsEdge(edge, true));
        }

        private static void AddVisibleHoleCenterPoints(List<CachedCircleEdge> visibleCircles, List<HoleInfo> holes,
            List<VisibleDrawingPoint> points)
        {
            if (holes == null || visibleCircles == null || visibleCircles.Count == 0) return;
            foreach (CachedCircleEdge c in visibleCircles)
            {
                foreach (HoleInfo hole in holes)
                {
                    if (hole == null || !hole.HasCenterLocation) continue;
                    double expectedRadius = hole.Diameter / 2.0;
                    if (Math.Abs(c.RadiusMm - expectedRadius) > 0.05 &&
                        (!hole.IsCounterbore || Math.Abs(c.RadiusMm - hole.CounterboreDiameter / 2.0) > 0.05)) continue;
                    double dot = Math.Abs(c.AxisX * hole.AxisDirectionX + c.AxisY * hole.AxisDirectionY + c.AxisZ * hole.AxisDirectionZ);
                    if (dot < 0.999) continue;
                    double dx = c.CenterX - hole.CenterX, dy = c.CenterY - hole.CenterY, dz = c.CenterZ - hole.CenterZ;
                    double cx = dy * hole.AxisDirectionZ - dz * hole.AxisDirectionY;
                    double cy = dz * hole.AxisDirectionX - dx * hole.AxisDirectionZ;
                    double cz = dx * hole.AxisDirectionY - dy * hole.AxisDirectionX;
                    if (Math.Sqrt(cx * cx + cy * cy + cz * cz) > 0.10) continue;
                    points.Add(new VisibleDrawingPoint { Entity = (Entity)(object)c.Edge, X = c.CenterX, Y = c.CenterY, Z = c.CenterZ });
                    break;
                }
            }
        }

        private static void AddHoleStations(List<VisibleDrawingPoint> points,
            List<double> stations, int axis, double minimum, double extent)
        {
            foreach (VisibleDrawingPoint point in points)
            {
                if (!(point.Entity is Edge) && point.SketchPoint == null) continue;
                double station = point.Coordinate(axis);
                if (station <= minimum + 0.05 || station >= minimum + extent - 0.05) continue;
                if (!stations.Any(value => Math.Abs(value - station) <= 0.05)) stations.Add(station);
            }
            stations.Sort();
        }

        private static void AddOrdinateSet(ModelDoc2 drawingModel, View view, VisibleDrawingPoint origin,
            List<VisibleDrawingPoint> vertices, List<VisibleDrawingPoint> edges, List<VisibleDrawingPoint> circularEdges,
            List<VisibleDrawingPoint> envelopeVertices, List<double> stations, int axis, double envelope,
            swAddOrdinateDims_e direction, double textX, double textY, HashSet<int> overallAxes,
            HashSet<string> profileStations, List<string> warnings, TransitionCache transitions,
            Func<VisibleDrawingPoint> createEnvelopeFallback = null)
        {
            const double toleranceMm = 0.05;
            SelectionMgr selection = drawingModel.SelectionManager as SelectionMgr;
            if (selection == null) return;
            SelectData data = selection.CreateSelectData();
            data.View = view;
            var requested = new[] { envelope }.Concat(stations)
                .Where(value => Math.Abs(value - origin.Coordinate(axis)) > toleranceMm)
                .Where(value => !overallAxes.Contains(axis) || Math.Abs(value - envelope) > toleranceMm)
                .ToList();
            if (requested.Count == 0) return;

            bool SelectOrigin()
            {
                if (origin.SketchPoint != null)
                {
                    // The point already belongs to this view's sketch.
                    return origin.SketchPoint.Select4(false, data) ||
                        selection.AddSelectionListObject(origin.SketchPoint, data);
                }
                return view.SelectEntity(origin.Entity, false) || origin.Entity.Select4(false, data) ||
                    selection.AddSelectionListObject(origin.Entity, data);
            }

            bool SelectTarget(VisibleDrawingPoint target, bool append)
            {
                if (target.SketchPoint != null)
                    return target.SketchPoint.Select4(append, data) ||
                        selection.AddSelectionListObject(target.SketchPoint, data);
                return view.SelectEntity(target.Entity, append) || target.Entity.Select4(append, data);
            }

            IEnumerable<VisibleDrawingPoint> Targets(double station)
            {
                var candidates = Math.Abs(station - envelope) <= toleranceMm
                    ? vertices.Concat(edges).Concat(circularEdges).Concat(envelopeVertices)
                    : circularEdges.Concat(vertices).Concat(edges);
                var matching = candidates.Where(point => Math.Abs(point.Coordinate(axis) - station) <= toleranceMm);
                return Math.Abs(station - envelope) <= toleranceMm
                    ? matching.Where(point => !(point.Entity is Vertex) || !VertexTouchesBlend((Vertex)point.Entity, transitions))
                    : matching;
            }

            string ProfileStationKey(double station)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:F2}:{2:F2}",
                    axis, origin.Coordinate(axis), station);
            }
            var targetsByStation = requested.Distinct()
                .Where(station => !profileStations.Contains(ProfileStationKey(station)))
                .ToDictionary(station => station, station => Targets(station).Distinct().ToList());
            requested = requested.Where(station => targetsByStation.ContainsKey(station) &&
                (targetsByStation[station].Count != 0 ||
                 (createEnvelopeFallback != null && Math.Abs(station - envelope) <= toleranceMm))).ToList();
            if (requested.Count == 0) return;

            var dimensioned = new List<double> { origin.Coordinate(axis) };
            HashSet<string> existingDimensions = new HashSet<string>(
                ViewDimensions(view).Select(display => display.GetNameForSelection()), StringComparer.Ordinal);
            Annotation groupMember = null;
            bool groupModeActive = false;
            int? ordinateError = null;
            string axisLabel = direction == swAddOrdinateDims_e.swHorizontalOrdinate ? "horizontal" : "vertical";
            drawingModel.SetPickMode();
            drawingModel.ClearSelection2(true);
            try
            {
                bool TryPlaceOrdinate(VisibleDrawingPoint target, double station, bool isOverall)
                {
                    int before = view.GetDisplayDimensionCount();
                    if (groupMember == null)
                    {
                        drawingModel.SetPickMode();
                        drawingModel.ClearSelection2(true);
                        if (!SelectOrigin() || selection.GetSelectedObjectCount2(-1) != 1)
                        {
                            warnings.Add(view.GetName2() + ": SolidWorks could not select the shared origin for the " +
                                axisLabel + " ordinate.");
                            return false;
                        }
                        if (!SelectTarget(target, true) || selection.GetSelectedObjectCount2(-1) != 2) return false;

                        bool horizontal = direction == swAddOrdinateDims_e.swHorizontalOrdinate;
                        double transverseOffset = horizontal
                            ? target.SheetY - origin.SheetY : target.SheetX - origin.SheetX;
                        bool canInferDirection = target.Entity is Vertex && Math.Abs(transverseOffset) < 0.001;
                        int result = drawingModel.Extension.AddOrdinateDimension((int)direction, textX, textY, 0);
                        if (result == (int)swCreateOrdDimError_e.swCreateOrdDimErr_OrdBadDir && canInferDirection)
                        {
                            drawingModel.SetPickMode();
                            drawingModel.ClearSelection2(true);
                            if (!SelectOrigin() || !SelectTarget(target, true) ||
                                selection.GetSelectedObjectCount2(-1) != 2) return false;
                            result = drawingModel.Extension.AddOrdinateDimension((int)swAddOrdinateDims_e.swOrdinate, textX, textY, 0);
                        }
                        ordinateError = result;
                        if (result != (int)swCreateOrdDimError_e.swCreateOrdDimErr_Success) return false;

                        DisplayDimension created = ViewDimensions(view).FirstOrDefault(display =>
                            IsOrdinateDimension(display) && !existingDimensions.Contains(display.GetNameForSelection()));
                        groupMember = created?.GetAnnotation() as Annotation;
                        if (groupMember == null)
                        {
                            warnings.Add(view.GetName2() + ": SolidWorks returned success but the new " +
                                axisLabel + " ordinate group was not found in the view.");
                            return false;
                        }
                        groupModeActive = true;
                    }
                    else
                    {
                        if (groupModeActive)
                        {
                            drawingModel.ClearSelection2(true);
                            SelectTarget(target, false);
                        }
                        if (!groupModeActive || view.GetDisplayDimensionCount() <= before)
                        {
                            drawingModel.SetPickMode();
                            groupModeActive = false;
                            drawingModel.ClearSelection2(true);
                            if (!groupMember.Select3(false, selection.CreateSelectData()) ||
                                !SelectTarget(target, true) || selection.GetSelectedObjectCount2(-1) != 2) return false;
                            drawingModel.EditOrdinate();
                            groupModeActive = true;
                            if (view.GetDisplayDimensionCount() == before)
                            {
                                drawingModel.ClearSelection2(true);
                                SelectTarget(target, false);
                            }
                        }
                        if (view.GetDisplayDimensionCount() <= before) return false;
                    }

                    dimensioned.Add(station);
                    if (isOverall) overallAxes.Add(axis);
                    profileStations.Add(ProfileStationKey(station));
                    return true;
                }

                foreach (double station in requested)
                {
                    if (dimensioned.Any(value => Math.Abs(value - station) <= toleranceMm)) continue;
                    bool isOverall = Math.Abs(station - envelope) <= toleranceMm;
                    bool placed = false;
                    foreach (VisibleDrawingPoint target in targetsByStation[station].Take(6))
                    {
                        if (TryPlaceOrdinate(target, station, isOverall))
                        {
                            placed = true;
                            break;
                        }
                    }
                    // If the extreme bounding end is a cylindrical/chamfered/rounded tip with no
                    // attachable straight/circular edge, project a view-owned extreme point so
                    // the overall bounding dimension is never omitted.
                    if (!placed && isOverall && createEnvelopeFallback != null)
                    {
                        VisibleDrawingPoint fallbackTarget = createEnvelopeFallback();
                        if (fallbackTarget != null)
                            TryPlaceOrdinate(fallbackTarget, station, isOverall: true);
                    }
                }
                if (groupMember == null)
                {
                    warnings.Add(view.GetName2() + ": " + axisLabel + " ordinate group was not created. " +
                        (ordinateError.HasValue ? "SolidWorks error " + ordinateError.Value +
                            " (" + (swCreateOrdDimError_e)ordinateError.Value + ")." : "No selectable target."));
                }
                else
                {
                    var omitted = requested.Where(station =>
                        !dimensioned.Any(value => Math.Abs(value - station) <= toleranceMm))
                        .Select(station => Math.Abs(station - origin.Coordinate(axis)))
                        .Distinct().OrderBy(value => value)
                        .Select(value => value.ToString("0.###", CultureInfo.InvariantCulture));
                    string omittedValues = string.Join(", ", omitted);
                    if (omittedValues.Length != 0)
                        warnings.Add(view.GetName2() + ": SolidWorks could not add these " +
                            axisLabel + " ordinates (mm): " + omittedValues);
                }
            }
            finally
            {
                drawingModel.SetPickMode();
                drawingModel.ClearSelection2(true);
            }
        }

        private static IEnumerable<DisplayDimension> ViewDimensions(View view)
        {
            // The reported count can omit members of an ordinate group.
            int remaining = Math.Max(64, view.GetDisplayDimensionCount() * 4 + 32);
            var visited = new HashSet<DisplayDimension>();
            for (DisplayDimension display = view.GetFirstDisplayDimension5();
                display != null && remaining-- > 0 && visited.Add(display); display = display.GetNext5())
                yield return display;
        }

        private static bool IsOrdinateDimension(DisplayDimension display)
        {
            int type = display.Type2;
            return type == (int)swDimensionType_e.swOrdinateDimension ||
                type == (int)swDimensionType_e.swHorOrdinateDimension ||
                type == (int)swDimensionType_e.swVertOrdinateDimension;
        }

        private static int GetProjectedAxis(double[] transform, int sheetAxis)
        {
            if (transform == null || transform.Length < 9) return -1;
            // SOLIDWORKS stores the three transformed model basis vectors in the
            // first nine entries of ArrayData. Only map orthogonal model axes.
            for (int axis = 0; axis < 3; axis++)
                if (Math.Abs(transform[axis * 3 + sheetAxis]) >= 0.999)
                    return axis;
            return -1;
        }

        private static List<double> GetVertexStations(ModelDoc2 source, int axis,
            double minimum, double maximum, List<double> confirmedShoulderStations,
            HashSet<object> excludedEdges, TransitionCache transitions)
        {
            var counts = new Dictionary<double, int>();

            PartDoc part = source as PartDoc;
            Array bodies = part == null ? null : part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies != null)
            {
                foreach (object bodyObject in bodies)
                {
                    Body2 body = bodyObject as Body2;
                    Array edges = body == null ? null : body.GetEdges() as Array;
                    if (edges == null) continue;
                    foreach (object edgeObject in edges)
                    {
                        Edge edge = edgeObject as Edge;
                        if (edge == null || excludedEdges.Contains(edgeObject) || transitions.IsEdge(edge)) continue;
                        Vertex[] endpoints = { edge.GetStartVertex() as Vertex, edge.GetEndVertex() as Vertex };
                        foreach (Vertex vertex in endpoints)
                        {
                            if (vertex == null || HasExcludedEdge(vertex, excludedEdges, transitions)) continue;
                            Array point = vertex == null ? null : vertex.GetPoint() as Array;
                            if (point == null || point.Length < 3) continue;
                            double value = Convert.ToDouble(point.GetValue(axis), CultureInfo.InvariantCulture) * 1000.0;
                            if (value < minimum - 0.05 || value > maximum + 0.05) continue;
                            double key = Math.Round(value, 2);
                            if (!counts.ContainsKey(key)) counts[key] = 0;
                            counts[key]++;
                        }
                    }
                }
            }

            var stations = new List<double> { minimum };
            foreach (double value in counts.Where(entry => entry.Value >= 2).Select(entry => entry.Key)
                .Where(value => value > minimum + 0.05 && value < maximum - 0.05)
                .Where(value => value - minimum >= 1.5 && maximum - value >= 1.5 ||
                    confirmedShoulderStations.Any(shoulder => Math.Abs(shoulder - value) <= 0.05))
                .Distinct().OrderBy(value => value))
            {
                if (value - stations[stations.Count - 1] >= 0.10 && maximum - value >= 0.10)
                    stations.Add(value);
            }
            stations.Add(maximum);
            return stations;
        }

        private static List<double> GetPlanarShoulderStations(ModelDoc2 source, int axis,
            double minimum, double maximum, View visibleView, TransitionCache transitions = null)
        {
            var stations = new List<double>();
            if (visibleView != null)
            {
                AddFaces(GetVisiblePartEntities(visibleView, swViewEntityType_e.swViewEntityType_Face));
            }
            else
            {
                var bodies = (source as PartDoc)?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
                if (bodies != null)
                    foreach (Body2 body in bodies.OfType<Body2>()) AddFaces(body.GetFaces() as Array);
            }
            stations.Sort();
            return stations;

            void AddFaces(Array faces)
            {
                if (faces == null) return;
                foreach (Face2 face in faces.OfType<Face2>())
                {
                    if (transitions != null && transitions.IsTextFace(face)) continue;
                    Surface surface = null;
                    try
                    {
                        surface = face.GetSurface() as Surface;
                        if (surface == null || !surface.IsPlane()) continue;
                        Array plane = surface.PlaneParams as Array;
                        if (plane == null || plane.Length < 6) continue;
                        double normal = Convert.ToDouble(plane.GetValue(axis), CultureInfo.InvariantCulture);
                        if (Math.Abs(normal) < 0.999) continue;
                        double station = Convert.ToDouble(plane.GetValue(axis + 3), CultureInfo.InvariantCulture) * 1000.0;
                        if (station <= minimum + 0.05 || station >= maximum - 0.05) continue;
                        if (!stations.Any(value => Math.Abs(value - station) <= 0.05))
                            stations.Add(Math.Round(station, 2));
                    }
                    finally
                    {
                        if (surface != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(surface);
                    }
                }
            }
        }

        private static void AddStations(List<double> stations, List<double> additions)
        {
            foreach (double station in additions)
                if (!stations.Any(value => Math.Abs(value - station) <= 0.05)) stations.Add(station);
            stations.Sort();
        }


        private static VisibleDrawingPoint CreateCommonOrdinateOrigin(ModelDoc2 drawingModel,
            View view, List<VisibleDrawingPoint> vertices, MathUtility mathUtility,
            MathTransform modelToView, double[] sharedDatumMm)
        {
            if (sharedDatumMm == null || sharedDatumMm.Length < 3) return null;
            try
            {
                // Project the exact same physical datum chosen on the largest
                // length-by-width view into every orthographic view.
                double[] modelOriginMeters = sharedDatumMm.Select(value => value / 1000.0).ToArray();
                double[] sheetPoint = ToSheetCoordinates(mathUtility, modelToView, modelOriginMeters);
                if (sheetPoint == null) return null;
                double sheetX = sheetPoint[0];
                double sheetY = sheetPoint[1];
                const double cornerToleranceMm = 0.005;
                VisibleDrawingPoint realCorner = (vertices ?? new List<VisibleDrawingPoint>()).FirstOrDefault(point =>
                    Math.Abs(point.X - sharedDatumMm[0]) <= cornerToleranceMm &&
                    Math.Abs(point.Y - sharedDatumMm[1]) <= cornerToleranceMm &&
                    Math.Abs(point.Z - sharedDatumMm[2]) <= cornerToleranceMm &&
                    Math.Abs(point.SheetX - sheetX * 1000.0) <= cornerToleranceMm &&
                    Math.Abs(point.SheetY - sheetY * 1000.0) <= cornerToleranceMm);
                if (realCorner != null) return realCorner;

                // A chamfered/rounded physical corner may have no model vertex.
                // Place a view-owned sketch point at the projected shared datum.
                Sketch viewSketch = view.GetSketch() as Sketch;
                MathTransform sheetToSketch = viewSketch?.ModelToSketchTransform;
                if (sheetToSketch == null)
                    throw new InvalidOperationException("SolidWorks did not provide a view sketch for the corner.");
                double[] sketchPointCoordinates = ToSheetCoordinates(mathUtility, sheetToSketch,
                    new[] { sheetX, sheetY, 0.0 });
                if (sketchPointCoordinates == null) return null;
                drawingModel.ClearSelection2(true);
                SketchManager sketchManager = drawingModel.SketchManager;
                bool addToDb = sketchManager.AddToDB;
                SketchPoint sketchPoint;
                try
                {
                    sketchManager.AddToDB = true;
                    sketchPoint = sketchManager.CreatePoint(sketchPointCoordinates[0], sketchPointCoordinates[1], 0.0);
                }
                finally
                {
                    sketchManager.AddToDB = addToDb;
                }
                if (sketchPoint == null)
                    throw new InvalidOperationException("SolidWorks refused to insert the corner point into the view.");
                if (!object.Equals(sketchPoint.GetSketch(), viewSketch))
                    throw new InvalidOperationException("SolidWorks created the corner point outside the intended view.");

                return new VisibleDrawingPoint
                {
                    SketchPoint = sketchPoint,
                    X = sharedDatumMm[0],
                    Y = sharedDatumMm[1],
                    Z = sharedDatumMm[2],
                    SheetX = sheetX * 1000.0,
                    SheetY = sheetY * 1000.0
                };
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Could not build the shared origin. " + ex.Message, ex);
            }
        }
        private sealed class EnvelopeSide
        {
            public double ModelStation;
            public double SheetPosition;
            public double ProjectedLength;
        }

        private static EnvelopeSide PickEnvelopeSide(EnvelopeSide current, double[] a, double[] b,
            double[] sheetA, double[] sheetB, int modelAxis, int sheetAxis, double envelopeStation)
        {
            const double envelopeToleranceMm = 0.05;
            const double projectionTolerance = 0.000001;
            int alongEdge = 1 - sheetAxis;
            double length = Math.Abs(sheetA[alongEdge] - sheetB[alongEdge]);
            if (length <= projectionTolerance ||
                Math.Abs(sheetA[sheetAxis] - sheetB[sheetAxis]) > projectionTolerance ||
                Math.Abs(a[modelAxis] - b[modelAxis]) * 1000.0 > envelopeToleranceMm)
                return current;

            double station = (a[modelAxis] + b[modelAxis]) * 500.0;
            if (Math.Abs(station - envelopeStation) > envelopeToleranceMm)
                return current;

            double position = (sheetA[sheetAxis] + sheetB[sheetAxis]) / 2.0;
            return current == null || length > current.ProjectedLength
                ? new EnvelopeSide { ModelStation = station, SheetPosition = position, ProjectedLength = length }
                : current;
        }

        private static void AddVisibleShoulderPoints(List<CachedCircleEdge> completeCircles, List<double> stations, int axis,
            HashSet<object> excludedEdges, List<VisibleDrawingPoint> points, TransitionCache transitions)
        {
            if (stations == null || stations.Count == 0 || completeCircles == null || completeCircles.Count == 0) return;

            foreach (CachedCircleEdge c in completeCircles)
            {
                if (c.Edge == null || excludedEdges.Contains(c.Edge) || transitions.IsEdge(c.Edge)) continue;
                double circleAxis = axis == 0 ? c.AxisX : axis == 1 ? c.AxisY : c.AxisZ;
                if (Math.Abs(circleAxis) < 0.999) continue;

                double station = axis == 0 ? c.CenterX : axis == 1 ? c.CenterY : c.CenterZ;
                if (!stations.Any(value => Math.Abs(value - station) <= 0.05)) continue;
                if (points.Any(point => point.Entity != null && point.Entity.Equals(c.Edge))) continue;
                points.Add(new VisibleDrawingPoint { Entity = (Entity)(object)c.Edge, X = c.CenterX, Y = c.CenterY, Z = c.CenterZ });
            }
        }

        private static void AddVisibleStationEdges(List<CachedLineEdge> visibleLines, List<double> stations, int axis,
            HashSet<object> excludedEdges,
            List<VisibleDrawingPoint> points, Func<Array, double[]> normalizeVertex, TransitionCache transitions)
        {
            if (stations == null || stations.Count == 0 || visibleLines == null || visibleLines.Count == 0) return;
            foreach (CachedLineEdge line in visibleLines)
            {
                if (line.Edge == null || line.StartPointM == null || line.EndPointM == null ||
                    excludedEdges.Contains(line.Edge) || transitions.IsEdge(line.Edge)) continue;
                double[] modelA = normalizeVertex(line.StartPointM);
                double[] modelB = normalizeVertex(line.EndPointM);
                if (modelA == null || modelB == null) continue;
                double ax = modelA[0] * 1000.0, ay = modelA[1] * 1000.0, az = modelA[2] * 1000.0;
                double bx = modelB[0] * 1000.0, by = modelB[1] * 1000.0, bz = modelB[2] * 1000.0;
                double aCoord = axis == 0 ? ax : axis == 1 ? ay : az;
                double bCoord = axis == 0 ? bx : axis == 1 ? by : bz;
                if (Math.Abs(aCoord - bCoord) > 0.05) continue;
                double station = (aCoord + bCoord) / 2.0;
                if (!stations.Any(value => Math.Abs(value - station) <= 0.05)) continue;
                if (points.Any(point => point.Entity != null && point.Entity.Equals(line.Edge))) continue;
                points.Add(new VisibleDrawingPoint
                {
                    Entity = (Entity)(object)line.Edge,
                    X = (ax + bx) / 2.0,
                    Y = (ay + by) / 2.0,
                    Z = (az + bz) / 2.0,
                    SheetX = (line.StartPointM[0] + line.EndPointM[0]) * 500.0,
                    SheetY = (line.StartPointM[1] + line.EndPointM[1]) * 500.0
                });
            }
        }

        private static void AddVisibleExtremeCircleEdges(List<CachedCircleEdge> completeCircles, double station, int axis,
            List<VisibleDrawingPoint> points)
        {
            if (completeCircles == null || completeCircles.Count == 0) return;
            foreach (CachedCircleEdge c in completeCircles)
            {
                if (c.Edge == null) continue;
                double circleAxis = axis == 0 ? c.AxisX : axis == 1 ? c.AxisY : c.AxisZ;
                if (Math.Abs(circleAxis) < 0.999) continue;
                double coord = axis == 0 ? c.CenterX : axis == 1 ? c.CenterY : c.CenterZ;
                if (Math.Abs(coord - station) > 0.05) continue;
                if (points.Any(point => point.Entity != null && point.Entity.Equals(c.Edge))) continue;
                points.Add(new VisibleDrawingPoint
                {
                    Entity = (Entity)(object)c.Edge,
                    X = c.CenterX,
                    Y = c.CenterY,
                    Z = c.CenterZ
                });
            }
        }

        private static void AddVisibleExtremeStationEdges(List<CachedLineEdge> visibleLines, double station, int axis,
            List<VisibleDrawingPoint> points, Func<Array, double[]> normalizeVertex, TransitionCache transitions)
        {
            if (visibleLines == null || visibleLines.Count == 0) return;
            foreach (CachedLineEdge line in visibleLines)
            {
                if (line.Edge == null || line.StartPointM == null || line.EndPointM == null ||
                    transitions.IsEdge(line.Edge, true)) continue;
                double[] modelA = normalizeVertex(line.StartPointM);
                double[] modelB = normalizeVertex(line.EndPointM);
                if (modelA == null || modelB == null) continue;
                double ax = modelA[0] * 1000.0, ay = modelA[1] * 1000.0, az = modelA[2] * 1000.0;
                double bx = modelB[0] * 1000.0, by = modelB[1] * 1000.0, bz = modelB[2] * 1000.0;
                double aCoord = axis == 0 ? ax : axis == 1 ? ay : az;
                double bCoord = axis == 0 ? bx : axis == 1 ? by : bz;
                if (Math.Abs(aCoord - bCoord) > 0.05 ||
                    Math.Abs((aCoord + bCoord) / 2.0 - station) > 0.05) continue;
                if (points.Any(point => point.Entity != null && point.Entity.Equals(line.Edge))) continue;
                points.Add(new VisibleDrawingPoint
                {
                    Entity = (Entity)(object)line.Edge,
                    X = (ax + bx) / 2.0,
                    Y = (ay + by) / 2.0,
                    Z = (az + bz) / 2.0,
                    SheetX = (line.StartPointM[0] + line.EndPointM[0]) * 500.0,
                    SheetY = (line.StartPointM[1] + line.EndPointM[1]) * 500.0
                });
            }
        }

        private static double[] ReadModelPoint(Array pointData)
        {
            if (pointData == null || pointData.Length < 3) return null;
            try
            {
                // IVertex::GetPoint is already in model-space coordinates, even
                // when the vertex was obtained from IView::GetVisibleEntities2.
                return new[]
                {
                    Convert.ToDouble(pointData.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToDouble(pointData.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToDouble(pointData.GetValue(2), CultureInfo.InvariantCulture)
                };
            }
            catch { return null; }
        }

        private static double[] ToSheetCoordinatesFast(double[] transformData, double[] modelPointM,
            MathUtility fallbackMath = null, MathTransform fallbackTransform = null)
        {
            if (modelPointM == null || modelPointM.Length < 3) return null;
            // SolidWorks IMathTransform::ArrayData stores:
            // [0..8] orthonormal 3x3 rotation, [9..11] translation, [12] uniform scale.
            if (transformData != null && transformData.Length >= 13 && Math.Abs(transformData[12]) > 1e-12)
            {
                double x = modelPointM[0], y = modelPointM[1], z = modelPointM[2];
                double s = transformData[12];
                return new[]
                {
                    (x * transformData[0] + y * transformData[3] + z * transformData[6]) * s + transformData[9],
                    (x * transformData[1] + y * transformData[4] + z * transformData[7]) * s + transformData[10],
                    (x * transformData[2] + y * transformData[5] + z * transformData[8]) * s + transformData[11]
                };
            }
            return ToSheetCoordinates(fallbackMath, fallbackTransform, modelPointM);
        }

        private static double[] ToSheetCoordinates(MathUtility mathUtility, MathTransform modelToView,
            Array pointData)
        {
            if (mathUtility == null || modelToView == null || pointData == null || pointData.Length < 3) return null;
            try
            {
                MathPoint point = mathUtility.CreatePoint(new[]
                {
                    Convert.ToDouble(pointData.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToDouble(pointData.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToDouble(pointData.GetValue(2), CultureInfo.InvariantCulture)
                }) as MathPoint;
                MathPoint transformed = point == null ? null : point.MultiplyTransform(modelToView) as MathPoint;
                Array coordinates = transformed == null ? null : transformed.ArrayData as Array;
                if (coordinates == null || coordinates.Length < 3) return null;
                return new[]
                {
                    Convert.ToDouble(coordinates.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToDouble(coordinates.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToDouble(coordinates.GetValue(2), CultureInfo.InvariantCulture)
                };
            }
            catch { return null; }
        }

        private static void CreateReferenceSheetDetails(
            ISldWorks app, DrawingDoc drawing, ModelDoc2 drawingModel, ModelDoc2 source, GeometryInfo geometry, string modelPath,
            string sheetName, double width, double height, List<string> failures, bool useJisStandard,
            bool suppressPocketPlatePositions, Action<string> progress,
            CylinderInfo cachedTurningAxis = null)
        {
            bool useProvidedA3Template = IsA3Landscape(width, height);
            // Declared here so both if(!useProvidedA3Template) blocks can access it.
            JISSheetLayout jisLayout = null;
            try
            {
                drawing.ActivateSheet(sheetName);
                if (!useProvidedA3Template)
                {
                    drawing.EditSheet();
                    drawingModel.ClearSelection2(true);
                    drawingModel.SketchManager.InsertSketch(true);

                    double left, right, bottom, top, middle, row;
                    if (useJisStandard)
                    {
                        JISSheetLayout layout = JISDrawingTemplate.Create(width, height);
                        jisLayout = layout;
                        CreateSheetLine(drawingModel, layout.FrameLeft, layout.FrameBottom, layout.FrameRight, layout.FrameBottom);
                        CreateSheetLine(drawingModel, layout.FrameRight, layout.FrameBottom, layout.FrameRight, layout.FrameTop);
                        CreateSheetLine(drawingModel, layout.FrameRight, layout.FrameTop, layout.FrameLeft, layout.FrameTop);
                        CreateSheetLine(drawingModel, layout.FrameLeft, layout.FrameTop, layout.FrameLeft, layout.FrameBottom);
                        AddJisCenterMarks(drawingModel, layout);

                        left = layout.TitleLeft;
                        right = layout.TitleRight;
                        bottom = layout.TitleBottom;
                        top = layout.TitleTop;
                        middle = (left + right) / 2.0;
                        row = bottom + (top - bottom) / 3.0;
                        double secondRow = bottom + 2.0 * (top - bottom) / 3.0;
                        CreateSheetLine(drawingModel, left, bottom, right, bottom);
                        CreateSheetLine(drawingModel, right, bottom, right, top);
                        CreateSheetLine(drawingModel, right, top, left, top);
                        CreateSheetLine(drawingModel, left, top, left, bottom);
                        CreateSheetLine(drawingModel, left, row, right, row);
                        CreateSheetLine(drawingModel, left, secondRow, right, secondRow);
                        CreateSheetLine(drawingModel, middle, bottom, middle, top);
                    }
                    else
                    {
                        right = width - 0.006;
                        left = Math.Max(0.006, right - 0.112);
                        bottom = 0.006;
                        top = 0.041;
                        middle = (left + right) / 2.0;
                        row = bottom + 0.0175;
                        CreateSheetLine(drawingModel, left, bottom, right, bottom);
                        CreateSheetLine(drawingModel, right, bottom, right, top);
                        CreateSheetLine(drawingModel, right, top, left, top);
                        CreateSheetLine(drawingModel, left, top, left, bottom);
                        CreateSheetLine(drawingModel, left, row, right, row);
                        CreateSheetLine(drawingModel, middle, bottom, middle, top);
                    }
                    drawingModel.SketchManager.InsertSketch(true);
                }

                // The supplied A3 .DRWDOT already owns its border, zone marks,
                // title block and notes. Do not draw another set over its sheet format.
                var detailTimer = Stopwatch.StartNew();
                void LogDetail(string step)
                {
                    Logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "[PERF][Detail] {0}: {1:0.00}s", step, detailTimer.Elapsed.TotalSeconds));
                    detailTimer.Restart();
                }
                var transitions = new TransitionCache(FindSketchTextExtrusionFaces(source));
                var viewEdgeCache = new ViewEdgeCache(transitions);
                LogDetail("FindSketchTextExtrusionFaces (" + transitions.TextFaceCount + " faces, " + transitions.TextEdgeCount + " edges)");
                ReportProgress(progress, 67, "Creating ordinate and overall dimensions");
                AddOverallDimensions(app, drawing, drawingModel, source, geometry, transitions, failures, modelPath,
                    suppressPocketPlatePositions, progress, cachedTurningAxis, viewEdgeCache);
                LogDetail("AddOverallDimensions");

                if (!useProvidedA3Template)
                {
                    string partLabel = Path.GetFileNameWithoutExtension(modelPath);
                    if (useJisStandard)
                    {
                        // jisLayout was already created at the top of this method (outer scope, line ~2410).
                        // Re-use it instead of calling JISDrawingTemplate.Create() a second time.
                        double left = jisLayout.TitleLeft;
                        double right = jisLayout.TitleRight;
                        double bottom = jisLayout.TitleBottom;
                        double top = jisLayout.TitleTop;
                        double middle = (left + right) / 2.0;
                        {
                            AddSheetNote(drawingModel, JISAnnotationRules.GetDrawingStandardNote(),
                                jisLayout.FrameLeft + 0.002, jisLayout.FrameTop - 0.006);
                            double rowHeight = (top - bottom) / 3.0;
                            AddSheetNote(drawingModel, "PART: " + partLabel, left + 0.0015, top - 0.005);
                            AddSheetNote(drawingModel, "DWG: " + partLabel, middle + 0.0015, top - 0.005);
                            AddSheetNote(drawingModel, "DATE: " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), left + 0.0015, bottom + rowHeight * 1.5 - 0.002);
                            AddSheetNote(drawingModel, "SCALE: AS SHOWN", middle + 0.0015, bottom + rowHeight * 1.5 - 0.002);
                            AddSheetNote(drawingModel, "PROJECTION: 3RD ANGLE", left + 0.0015, bottom + 0.0025);
                            AddSheetNote(drawingModel, "UNIT: mm | " + JISStandard.Designation, middle + 0.0015, bottom + 0.0025);
                        }
                    }
                    else
                    {
                        double right = width - 0.006;
                        double left = Math.Max(0.006, right - 0.112);
                        double bottom = 0.006;
                        double top = 0.041;
                        double middle = (left + right) / 2.0;
                        double row = bottom + 0.0175;
                        AddSheetNote(drawingModel, "PART: " + partLabel, left + 0.002, top - 0.006);
                        AddSheetNote(drawingModel, "DWG: " + partLabel, middle + 0.002, top - 0.006);
                        AddSheetNote(drawingModel, "DATE: " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), left + 0.002, row - 0.006);
                        AddSheetNote(drawingModel, "SCALE: AS SHOWN", middle + 0.002, row - 0.006);
                    }
                }

                if (source != null)
                {
                    if (geometry.Holes.Count == 0 && geometry.Cylinders.Any(c => c != null))
                        failures.Add(Path.GetFileName(modelPath) + ": cylindrical faces were found, but no hole topology was verified; no hole callout was guessed from diameter alone.");
                    // Dense patterns use only the nominal Ø3 mm hole group.
                    var holeGroups = geometry.Holes
                        .Where(h => h != null && !IsCurvedMouthBore(h) && (h.IsCounterbore || h.IsCountersink || h.IsThreaded || h.Diameter > 0))
                        .GroupBy(HoleCalloutKey).ToList();
                    ReportProgress(progress, 73, "Creating hole quantity callouts");
                    AddSmartHoleDimensions(drawingModel, drawing,
                        FindMainDrawingView(drawing, geometry, cachedTurningAxis), holeGroups, failures, modelPath, transitions,
                        geometry, app.GetMathUtility() as MathUtility, width, height, viewEdgeCache);
                    LogDetail("AddSmartHoleDimensions");
                    AddCurvedBoreCallouts(drawingModel, drawing, geometry, app.GetMathUtility() as MathUtility, failures, modelPath, cachedTurningAxis);
                    LogDetail("AddCurvedBoreCallouts");
                    ReportProgress(progress, 78, "Creating slot and blend dimensions");
                    AddSlotCallouts(app.GetMathUtility() as MathUtility, drawingModel, drawing,
                        geometry.Slots, failures, modelPath, viewEdgeCache);
                    LogDetail("AddSlotCallouts");
                    CylinderInfo turning = cachedTurningAxis;
                    var blends = turning == null ? geometry.Fillets : geometry.Fillets.Where(fillet =>
                        fillet != null && fillet.IsNativeFeature).ToList();
                    AddBlendRadiusDimensions(drawingModel, drawing, blends, geometry.Slots,
                        failures, modelPath, viewEdgeCache);
                    LogDetail("AddBlendRadiusDimensions");
                    ReportProgress(progress, 82, "Placing thread labels");
                    AddThreadHoleNotes(app.GetMathUtility() as MathUtility, drawingModel, drawing,
                        geometry, geometry.Holes, failures, modelPath, transitions);
                    LogDetail("AddThreadHoleNotes");
                    ShowCounterboreHiddenLines(drawing, geometry.Holes, failures, modelPath);

                    if (useJisStandard)
                    {
                        ReportProgress(progress, 85, "Creating chamfer dimensions");
                        AddNativeChamferDimensions(drawing, drawingModel, source, geometry, transitions, failures, modelPath, app.GetMathUtility() as MathUtility, cachedTurningAxis, viewEdgeCache);
                        LogDetail("AddNativeChamferDimensions");
                        if (turning != null)
                        {
                            bool blend = false;
                            for (View v = (drawing.GetFirstView() as View)?.GetNextView() as View;
                                v != null && !blend; v = v.GetNextView() as View)
                            {
                                var box = v.GetOutline() as double[];
                                if (box != null && GetProjectedAxis(v.ModelToViewTransform?.ArrayData as double[], 2) >= 0)
                                    blend = TryTurningSilhouetteDimension(drawing, drawingModel, v, false, box[0] - 0.012, box[3] + 0.008);
                            }
                            if (!blend) failures.Add("Could not create a radial dimension on a visible turning blend.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Add(Path.GetFileName(modelPath) + ": reference title block or hole note skipped (" + ex.Message + ").");
            }
        }
        private static bool CreateSheetLine(ModelDoc2 drawingModel, double x1, double y1, double x2, double y2)
        {
            SketchSegment segment = drawingModel.SketchManager.CreateLine(x1, y1, 0, x2, y2, 0) as SketchSegment;
            if (segment == null) return false;
            segment.Color = 0;
            return true;
        }

        private static void ShowCounterboreHiddenLines(DrawingDoc drawing, List<HoleInfo> holes,
            List<string> failures, string modelPath)
        {
            var bores = holes.Where(hole => hole.IsCounterbore).ToList();
            if (bores.Count == 0) return;
            var dimViews = new List<View>();
            for (View v = (drawing.GetFirstView() as View)?.GetNextView() as View;
                v != null; v = v.GetNextView() as View)
                if (IsDimensionView(v)) dimViews.Add(v);

            foreach (View view in dimViews)
            {
                double[] transform = view.ModelToViewTransform?.ArrayData as double[];
                var faceOnBores = bores.Where(hole => IsFaceOnToHole(transform, hole)).ToList();
                if (faceOnBores.Count == 0) continue;
                // If an opposite view already looks directly at the back-side counterbores,
                // keep this view clean (hidden lines removed) instead of showing dashed back-side rings.
                if (HasOppositeView(dimViews, transform) && faceOnBores.All(hole => IsBackSideCounterbore(transform, hole)))
                    continue;
                if (!view.SetDisplayMode3(false, (int)swDisplayMode_e.swHIDDEN_GREYED, false, false))
                    failures.Add(Path.GetFileName(modelPath) + ": could not show hidden counterbore edges in " + view.GetName2() + ".");
            }
        }

        private static bool IsCurvedMouthBore(HoleInfo hole)
        {
            return hole?.FeatureName == "Cross-drilled through hole (two curved mouths)";
        }

        private static void AddCurvedBoreCallouts(ModelDoc2 model, DrawingDoc drawing, GeometryInfo geometry,
            MathUtility math, List<string> failures, string modelPath, CylinderInfo cachedTurningAxis = null)
        {
            var main = FindMainDrawingView(drawing, geometry, cachedTurningAxis);
            foreach (HoleInfo hole in geometry.Holes.Where(IsCurvedMouthBore))
            {
                var views = new List<View>();
                for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                    view != null; view = view.GetNextView() as View)
                    if (IsDimensionView(view)) views.Add(view);
                var boreEdges = new List<Edge>();
                if (hole.TargetEdge is Edge rim)
                {
                    boreEdges.Add(rim);
                    var adjacent = rim.GetTwoAdjacentFaces2() as Array;
                    if (adjacent != null)
                        foreach (Face2 face in adjacent.OfType<Face2>())
                            if (face.FaceInSurfaceSense() && (face.GetSurface() as Surface)?.IsCylinder() == true &&
                                face.GetEdges() is Array edges)
                                boreEdges.AddRange(edges.OfType<Edge>());
                }
                bool placed = false;
                foreach (View view in views.OrderByDescending(v => v.GetName2() == main?.GetName2()))
                {
                    var transform = view.ModelToViewTransform;
                    if (!IsFaceOnToHole(transform?.ArrayData as double[], hole)) continue;
                    Edge target = boreEdges.FirstOrDefault(edge => view.GetCorrespondingEntity(edge) != null);
                    if (target == null) continue;
                    var center = ToSheetCoordinates(math, transform,
                        new[] { hole.CenterX / 1000.0, hole.CenterY / 1000.0, hole.CenterZ / 1000.0 });
                    var outline = view.GetOutline() as double[];
                    if (center == null || outline == null || !drawing.ActivateView(view.GetName2())) continue;
                    model.ClearSelection2(true);
                    if (!(target is Entity entity)) continue;
                    var selection = model.SelectionManager as SelectionMgr;
                    var data = selection?.CreateSelectData();
                    if (data == null) continue;
                    data.View = view;
                    if (!view.SelectEntity(entity, false) && !entity.Select4(false, data)) continue;
                    var note = model.InsertNote(FormatHoleCallout(hole, 1)) as Note;
                    var annotation = note?.GetAnnotation() as Annotation;
                    if (annotation == null) continue;
                    annotation.SetLeader3((int)swLeaderStyle_e.swBENT,
                        (int)swLeaderSide_e.swLS_LEFT, true, false, false, false);
                    annotation.SetPosition(center[0], outline[3] + 0.012, 0);
                    placed = annotation.GetAttachedEntityCount3() > 0;
                    if (!placed)
                    {
                        model.ClearSelection2(true);
                        if (annotation.Select3(false, null)) model.Extension.DeleteSelection2(0);
                    }
                    model.ClearSelection2(true);
                    if (placed) break;
                }
                if (!placed) failures.Add("Could not attach a diameter callout to the curved cross-bore mouth.");
            }
        }

        private static bool IsFaceOnToHole(double[] transform, HoleInfo hole)
        {
            return transform != null && transform.Length >= 9 &&
                Math.Abs(transform[2] * hole.AxisDirectionX +
                    transform[5] * hole.AxisDirectionY + transform[8] * hole.AxisDirectionZ) >= 0.999;
        }

        private static bool IsBackSideCounterbore(double[] transform, HoleInfo hole)
        {
            if (!hole.IsCounterbore || hole.CounterboreOpeningSign == 0 || transform == null || transform.Length < 9)
                return false;
            double alignment = transform[2] * hole.AxisDirectionX +
                transform[5] * hole.AxisDirectionY + transform[8] * hole.AxisDirectionZ;
            return alignment * hole.CounterboreOpeningSign < -0.999;
        }

        private static void AddSmartHoleDimensions(ModelDoc2 drawingModel, DrawingDoc drawing,
            View mainView, List<IGrouping<string, HoleInfo>> groups,
            List<string> failures, string modelPath, TransitionCache transitions, GeometryInfo geometry, MathUtility mathUtility, double sheetWidth, double sheetHeight,
            ViewEdgeCache viewEdgeCache = null)
        {
            if (mainView == null || groups == null || groups.Count == 0) return;
            bool densePattern = geometry.Holes.Count(h => h != null) > 30;
            var views = new List<View> { mainView };
            View cursor = drawing.GetFirstView() as View;
            while (cursor != null)
            {
                string name = cursor.GetName2();
                if (IsDimensionView(cursor) && !views.Any(v => v.GetName2() == name))
                    views.Add(cursor);
                cursor = cursor.GetNextView() as View;
            }

            var occupied = new List<Tuple<double, double, double, double>>();
            for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                view != null; view = view.GetNextView() as View)
            {
                foreach (DisplayDimension dim in ViewDimensions(view))
                {
                    var position = (dim.GetAnnotation() as Annotation)?.GetPosition() as double[];
                    if (position != null && position.Length >= 2)
                        occupied.Add(Tuple.Create(position[0], position[1], 0.010, 0.003));
                }
            }
            var localCache = viewEdgeCache ?? new ViewEdgeCache(transitions);
            var hiddenLineEnabled = new HashSet<string>(StringComparer.Ordinal);
            foreach (View v in views)
            {
                try
                {
                    if (v.GetDisplayMode2() == (int)swDisplayMode_e.swHIDDEN_GREYED)
                        hiddenLineEnabled.Add(v.GetName2());
                }
                catch { }
            }
            List<CachedCircleEdge> ReadHoleEdges(View view) => localCache.Get(view).CompleteCircles;

            var leaders = new List<Tuple<double[], double[]>>();
            foreach (IGrouping<string, HoleInfo> group in groups)
            {
                List<HoleInfo> groupHoles = group.ToList();
                HoleInfo hole = groupHoles[0];
                var targets = new List<Tuple<double, string>>();
                if (hole.Diameter > 0)
                    targets.Add(Tuple.Create(hole.Diameter, hole.IsCounterbore ? " C/Bore" : hole.IsThrough ? " Thru" :
                        hole.IsBlind && hole.Depth > 0 ?  " Depth " + hole.Depth.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty));
                if (hole.IsCounterbore && !hole.IsThrough && hole.CounterboreDiameter > 0)
                    targets.Add(Tuple.Create(hole.CounterboreDiameter, " C'BORE " + hole.CounterboreDepth.ToString("0.##", CultureInfo.InvariantCulture) + " DEEP"));
                else if (hole.IsCountersink && hole.CountersinkDiameter > 0)
                    targets.Add(Tuple.Create(hole.CountersinkDiameter, " CSK " + hole.CountersinkAngle.ToString("0.#", CultureInfo.InvariantCulture) + "°"));

                foreach (Tuple<double, string> target in targets)
                {
                    // A same-size hole group can span multiple orthographic views.
                    // Count only the holes with a matching circular edge in each view.
                    double EdgeDiameter(HoleInfo item) => group.Key.StartsWith("MetricThru|", StringComparison.Ordinal)
                        ? item.Diameter : target.Item1;
                    var unassigned = new List<HoleInfo>(groupHoles);
                    foreach (View candidate in views)
                    {
                        if (unassigned.Count == 0) break;
                        MathTransform candidateXform = candidate.ModelToViewTransform;
                        double[] transform = candidateXform?.ArrayData as double[];
                        bool candidateDenseFace = densePattern && (candidate.GetName2() == mainView.GetName2() ||
                            geometry.Holes.Count(h => h != null && IsFaceOnToHole(transform, h)) > 30);
                        if (candidateDenseFace && target != targets[0] && Math.Abs(hole.Diameter - 3.0) > 0.05) continue;
                        List<HoleInfo> allFaceOn = unassigned.Where(item => IsFaceOnToHole(transform, item)).ToList();
                        if (allFaceOn.Count == 0) continue;
                        int viewAxis = GetProjectedAxis(transform, 2);
                        bool hasOpposite = HasOppositeView(views, transform);

                        // Partition into front-opening holes vs back-opening holes, and pair any
                        // opposite-same holes (identical diameter/depth/type at matching transverse coords)
                        // so they are ALWAYS dimensioned once on 1 view with "Opposite same".
                        var frontCandidates = allFaceOn.Where(item => !IsBackSideBlindHole(geometry, transform, item)).ToList();
                        var backCandidates = allFaceOn.Where(item => IsBackSideBlindHole(geometry, transform, item)).ToList();
                        var oppositePairs = new Dictionary<HoleInfo, HoleInfo>();
                        var unmatchedBack = new List<HoleInfo>(backCandidates);
                        if (viewAxis >= 0 && frontCandidates.Count > 0 && unmatchedBack.Count > 0)
                        {
                            foreach (HoleInfo fHole in frontCandidates)
                            {
                                HoleInfo match = unmatchedBack.FirstOrDefault(bHole => AreOppositeSameHoles(geometry, viewAxis, fHole, bHole));
                                if (match != null)
                                {
                                    oppositePairs[fHole] = match;
                                    unmatchedBack.Remove(match);
                                }
                            }
                        }

                        // On views that have an opposite view, only handle front holes (+ their opposite-same partners);
                        // unmatched back-side holes belong to the opposite view.
                        List<HoleInfo> faceOnHoles = hasOpposite
                            ? frontCandidates
                            : frontCandidates.Concat(unmatchedBack).ToList();
                        if (faceOnHoles.Count == 0) continue;

                        Array outline = candidate.GetOutline() as Array;
                        if (outline == null || outline.Length < 4) continue;
                        string viewName = candidate.GetName2();
                        List<CachedCircleEdge> holeCircles = ReadHoleEdges(candidate);
                        bool hiddenModeActive = hiddenLineEnabled.Contains(viewName);
                        List<HoleInfo> viewHoles = faceOnHoles
                            .Where(item => HasMatchingHoleCircle(holeCircles, item, EdgeDiameter(item)) ||
                                (hiddenModeActive && HasMatchingHiddenTargetEdge(item, EdgeDiameter(item)))).ToList();
                        if (!hasOpposite && !hiddenModeActive &&
                            (viewHoles.Count == 0 || unmatchedBack.Count > 0) &&
                            candidate.SetDisplayMode3(false, (int)swDisplayMode_e.swHIDDEN_GREYED, false, false))
                        {
                            hiddenLineEnabled.Add(viewName);
                            hiddenModeActive = true;
                            drawingModel.EditRebuild3();
                            localCache.Invalidate(viewName);
                            holeCircles = ReadHoleEdges(candidate);
                            viewHoles = faceOnHoles
                                .Where(item => HasMatchingHoleCircle(holeCircles, item, EdgeDiameter(item)) ||
                                    HasMatchingHiddenTargetEdge(item, EdgeDiameter(item))).ToList();
                        }
                        if (viewHoles.Count == 0) continue;

                        // Build up to 3 clean disjoint callout buckets:
                        // (1) Front holes WITH opposite-same partners -> "Opposite same" (consumes both sides!)
                        // (2) Front holes WITHOUT opposite-same partners -> standard callout
                        // (3) Unmatched back-side holes (only when !hasOpposite) -> "From back side"
                        var buckets = new List<Tuple<List<HoleInfo>, List<HoleInfo>, string>>();
                        var pairedFrontVisible = viewHoles.Where(h => oppositePairs.ContainsKey(h)).ToList();
                        if (pairedFrontVisible.Count > 0)
                            buckets.Add(Tuple.Create(pairedFrontVisible,
                                pairedFrontVisible.Select(h => oppositePairs[h]).ToList(), "Opposite same"));
                        var unpairedFrontVisible = viewHoles.Where(h => !oppositePairs.ContainsKey(h) && !IsBackSideBlindHole(geometry, transform, h)).ToList();
                        if (unpairedFrontVisible.Count > 0)
                            buckets.Add(Tuple.Create(unpairedFrontVisible, new List<HoleInfo>(), (string)null));
                        var unmatchedBackVisible = viewHoles.Where(h => IsBackSideBlindHole(geometry, transform, h)).ToList();
                        if (unmatchedBackVisible.Count > 0)
                            buckets.Add(Tuple.Create(unmatchedBackVisible, new List<HoleInfo>(), "From back side"));

                        foreach (var bucket in buckets)
                        {
                            List<HoleInfo> sideHoles = bucket.Item1;
                            List<HoleInfo> opposite = bucket.Item2;
                            string below = bucket.Item3;
                            int count = sideHoles.Count + opposite.Count;
                            string prefix = count > 1 ? count.ToString(CultureInfo.InvariantCulture) + " - " : string.Empty;
                            string threadCallout = hole.IsThreaded && hole.ThreadDiameter > 0
                                ? prefix +
                                    "M" + hole.ThreadDiameter.ToString("0.##", CultureInfo.InvariantCulture) +
                                    (hole.ThreadTerminationDiameter > 0
                                        ? " depth to <MOD-DIAM>" + hole.ThreadTerminationDiameter.ToString("0.##", CultureInfo.InvariantCulture)
                                        : hole.IsThrough ? " Thru" : hole.IsBlind && hole.Depth > 0
                                            ? " Depth " + hole.Depth.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty)
                                : null;
                            var box = outline as double[];
                            if (box == null) continue;
                            double halfWidth = Math.Max(0.012,
                                (threadCallout?.Length ?? (prefix.Length + target.Item2.Length + 7)) * 0.0011);
                            var placements = sideHoles.Select(representative =>
                            {
                                var center = ToSheetCoordinatesFast(transform,
                                    new[] { representative.CenterX / 1000.0, representative.CenterY / 1000.0,
                                        representative.CenterZ / 1000.0 }, mathUtility, candidateXform);
                                return center == null ? null : Tuple.Create(representative, center,
                                    FindHoleCalloutPosition(center, box, halfWidth, sheetWidth, sheetHeight, occupied, leaders));
                            }).Where(item => item != null && item.Item3 != null)
                                .OrderBy(item => item.Item3[2]);
                            if (!drawing.ActivateView(candidate.GetName2())) continue;
                            bool placed = false;
                            foreach (var placement in placements)
                            {
                                var position = placement.Item3;
                                if (!TryAddSmartDiameterDimension(drawingModel, candidate, holeCircles, placement.Item1,
                                    EdgeDiameter(placement.Item1), prefix, target.Item2, position[0], position[1],
                                    threadCallout, below, allowHiddenTargetEdge: hiddenModeActive))
                                    continue;
                                occupied.Add(Tuple.Create(position[0], position[1], halfWidth, below != null ? 0.005 : 0.003));
                                leaders.Add(Tuple.Create(placement.Item2, position));
                                placed = true;
                                break;
                            }
                            if (!placed) continue;
                            foreach (HoleInfo assigned in sideHoles.Concat(opposite)) unassigned.Remove(assigned);
                        }
                    }
                    if (unassigned.Count > 0)
                        failures.Add(Path.GetFileName(modelPath) + ": Smart Dimension could not find a visible circular edge for Ø" +
                            target.Item1.ToString("0.##", CultureInfo.InvariantCulture) + " on " + unassigned.Count + " hole(s).");
                }
            }
            drawingModel.ClearSelection2(true);
        }

        private static double[] FindHoleCalloutPosition(double[] center, double[] box,
            double halfWidth, double sheetWidth, double sheetHeight,
            List<Tuple<double, double, double, double>> occupied, List<Tuple<double[], double[]>> leaders)
        {
            const double halfHeight = 0.003;
            double[] best = null;
            double Cross(double[] a, double[] b, double[] c) =>
                (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);
            foreach (double radius in new[] { 0.009, 0.014, 0.022, 0.032, 0.045, 0.060 })
            {
                if (best != null && radius >= best[2]) break;
                for (int direction = 0; direction < 16; direction++)
                {
                    double angle = (direction + 0.5) * Math.PI / 8;
                    double x = center[0] + Math.Cos(angle) * radius;
                    double y = center[1] + Math.Sin(angle) * radius;
                    if (x - halfWidth < 0.008 || x + halfWidth > sheetWidth - 0.008 ||
                        y < 0.012 || y > sheetHeight - 0.012 ||
                        (y < 0.065 && x + halfWidth > sheetWidth * 0.40)) continue;
                    var point = new[] { x, y };
                    double score = radius;
                    if (x + halfWidth > box[0] && x - halfWidth < box[2] &&
                        y + halfHeight > box[1] && y - halfHeight < box[3]) score += 0.012;
                    if (best != null && score >= best[2]) continue;
                    foreach (var other in occupied)
                    {
                        if (Math.Abs(other.Item1 - x) < other.Item3 + halfWidth &&
                            Math.Abs(other.Item2 - y) < other.Item4 + halfHeight) score += 0.25;
                        for (int step = 1; step < 6; step++)
                        {
                            double fraction = step / 6.0;
                            if (Math.Abs(other.Item1 - (center[0] + (x - center[0]) * fraction)) < other.Item3 &&
                                Math.Abs(other.Item2 - (center[1] + (y - center[1]) * fraction)) < other.Item4)
                            {
                                score += 0.06;
                                break;
                            }
                        }
                    }
                    if (best != null && score >= best[2]) continue;
                    foreach (var leader in leaders)
                    {
                        if (Cross(center, point, leader.Item1) * Cross(center, point, leader.Item2) < 0 &&
                            Cross(leader.Item1, leader.Item2, center) * Cross(leader.Item1, leader.Item2, point) < 0)
                            score += 0.08;
                    }
                    if (best == null || score < best[2]) best = new[] { x, y, score };
                }
            }
            return best;
        }

        private static bool HasMatchingHoleCircle(List<CachedCircleEdge> circles, HoleInfo hole, double diameter)
        {
            if (hole == null || circles == null) return false;
            double expectedRadius = diameter / 2.0;
            foreach (CachedCircleEdge c in circles)
            {
                if (Math.Abs(c.RadiusMm - expectedRadius) > 0.05) continue;
                double dot = Math.Abs(c.AxisX * hole.AxisDirectionX + c.AxisY * hole.AxisDirectionY + c.AxisZ * hole.AxisDirectionZ);
                if (dot < 0.999) continue;
                double dx = c.CenterX - hole.CenterX, dy = c.CenterY - hole.CenterY, dz = c.CenterZ - hole.CenterZ;
                double cx = dy * hole.AxisDirectionZ - dz * hole.AxisDirectionY;
                double cy = dz * hole.AxisDirectionX - dx * hole.AxisDirectionZ;
                double cz = dx * hole.AxisDirectionY - dy * hole.AxisDirectionX;
                if (Math.Sqrt(cx * cx + cy * cy + cz * cz) <= 0.10) return true;
            }
            return false;
        }

        private sealed class VisibleSlotTarget
        {
            public SlotInfo Slot;
            public Edge ModelEdge;
            public Edge VisibleEdge;
        }

        private static void AddSlotCallouts(MathUtility mathUtility, ModelDoc2 drawingModel,
            DrawingDoc drawing, List<SlotInfo> slots, List<string> failures, string modelPath,
            ViewEdgeCache viewEdgeCache = null)
        {
            List<SlotInfo> recognized = (slots ?? new List<SlotInfo>())
                .Where(slot => slot != null && slot.RadiusMm > 0 && slot.IsThrough)
                .ToList();
            if (recognized.Count == 0) return;

            var views = new List<View>();
            View sheet = drawing.GetFirstView() as View;
            View candidate = sheet == null ? null : sheet.GetNextView() as View;
            while (candidate != null)
            {
                int type = candidate.Type;
                if ((type == (int)swDrawingViewTypes_e.swDrawingStandardView ||
                     type == (int)swDrawingViewTypes_e.swDrawingProjectedView ||
                     type == (int)swDrawingViewTypes_e.swDrawingNamedView) && !views.Any(view => view.GetName2() == candidate.GetName2()))
                    views.Add(candidate);
                candidate = candidate.GetNextView() as View;
            }

            // Pre-extract each slot's valid target semicircles ONCE (avoids O(slots * views * edges) COM calls).
            var slotTargetsCache = new Dictionary<SlotInfo, List<Tuple<Edge, double[], double>>>();
            foreach (SlotInfo slot in recognized)
            {
                var list = new List<Tuple<Edge, double[], double>>();
                foreach (object targetObject in slot.TargetEdges ?? new List<object>())
                {
                    Edge modelEdge = targetObject as Edge;
                    double[] modelCenter;
                    double modelRadius;
                    if (modelEdge != null && TryReadSemicircle(modelEdge, out modelCenter, out modelRadius) &&
                        Math.Abs(modelRadius - slot.RadiusMm) <= 0.05)
                        list.Add(Tuple.Create(modelEdge, modelCenter, modelRadius));
                }
                slotTargetsCache[slot] = list;
            }

            var groups = recognized.GroupBy(slot => string.Join("|", new[]
            {
                Math.Round(slot.RadiusMm, 2).ToString("0.00", CultureInfo.InvariantCulture),
                slot.IsThrough ? "THRU" : "BLIND",
                Math.Round(slot.DepthMm, 2).ToString("0.00", CultureInfo.InvariantCulture)
            })).ToList();
            int calloutIndex = 0;
            foreach (var group in groups)
            {
                var unassigned = group.ToList();
                foreach (View view in views)
                {
                    if (unassigned.Count == 0) break;
                    MathTransform viewXform = view.ModelToViewTransform;
                    double[] transform = viewXform?.ArrayData as double[];
                    List<SlotInfo> faceOn = unassigned.Where(slot => IsFaceOnToSlot(transform, slot)).ToList();
                    if (faceOn.Count == 0) continue;
                    List<CachedCircleEdge> visibleSemicircles = viewEdgeCache != null
                        ? viewEdgeCache.Get(view).Semicircles
                        : ViewEdgeSnapshot.Build(view, null).Semicircles;
                    if (visibleSemicircles == null || visibleSemicircles.Count == 0) continue;

                    var targets = faceOn.Select(slot => FindVisibleSlotTarget(view, visibleSemicircles, slot, slotTargetsCache[slot]))
                        .Where(target => target != null).ToList();
                    if (targets.Count == 0) continue;
                    Array outline = view.GetOutline() as Array;
                    if (outline == null || outline.Length < 4) continue;

                    SlotInfo first = targets[0].Slot;
                    string callout = (targets.Count * 2).ToString(CultureInfo.InvariantCulture) +
                        "- R" + first.RadiusMm.ToString("0.##", CultureInfo.InvariantCulture) +
                        (first.IsThrough ? " Thru" : " Depth " + first.DepthMm.ToString("0.##", CultureInfo.InvariantCulture));
                    double[] center = ToSheetCoordinatesFast(transform, new[]
                    {
                        first.CenterX / 1000.0, first.CenterY / 1000.0, first.CenterZ / 1000.0
                    }, mathUtility, viewXform);
                    if (center == null) continue;
                    double x0 = Convert.ToDouble(outline.GetValue(0), CultureInfo.InvariantCulture);
                    double y0 = Convert.ToDouble(outline.GetValue(1), CultureInfo.InvariantCulture);
                    double x1 = Convert.ToDouble(outline.GetValue(2), CultureInfo.InvariantCulture);
                    double y1 = Convert.ToDouble(outline.GetValue(3), CultureInfo.InvariantCulture);
                    double gap = Math.Max(0.006, Math.Min(0.018, (y1 - y0) * 0.08));
                    double textX = Math.Max(x0 + 0.004, Math.Min(x1 - 0.004, center[0]));
                    double textY = Math.Min(y1 - 0.002, center[1] + gap * (1.0 + calloutIndex * 0.15));
                    drawing.ActivateView(view.GetName2());
                    if (!TryAddArcSmartDimension(drawingModel, view, targets[0].VisibleEdge,
                        callout, textX, textY)) continue;

                    calloutIndex++;
                    foreach (VisibleSlotTarget target in targets) unassigned.Remove(target.Slot);
                }
                foreach (SlotInfo missing in unassigned)
                    failures.Add(Path.GetFileName(modelPath) + ": no face-on drawing view could dimension the oval slot R" +
                        missing.RadiusMm.ToString("0.##", CultureInfo.InvariantCulture) + ".");
            }
            drawingModel.ClearSelection2(true);
        }

        private static bool IsFaceOnToSlot(double[] transform, SlotInfo slot)
        {
            return transform != null && transform.Length >= 9 &&
                Math.Abs(transform[2] * slot.AxisDirectionX +
                    transform[5] * slot.AxisDirectionY + transform[8] * slot.AxisDirectionZ) >= 0.999;
        }

        private static VisibleSlotTarget FindVisibleSlotTarget(View view, List<CachedCircleEdge> visibleSemicircles,
            SlotInfo slot, List<Tuple<Edge, double[], double>> slotTargetCircles)
        {
            if (view == null || visibleSemicircles == null || slot == null || slotTargetCircles == null || slotTargetCircles.Count == 0) return null;
            // Prefer SolidWorks' own topology correspondence.
            foreach (var targetInfo in slotTargetCircles)
            {
                Edge corresponding = view.GetCorrespondingEntity(targetInfo.Item1) as Edge;
                if (corresponding == null) continue;
                foreach (CachedCircleEdge visible in visibleSemicircles)
                {
                    if (Math.Abs(visible.RadiusMm - slot.RadiusMm) > 0.05) continue;
                    if (object.Equals(corresponding, visible.Edge))
                        return new VisibleSlotTarget { Slot = slot, ModelEdge = targetInfo.Item1, VisibleEdge = visible.Edge };
                }
            }

            // Geometric fallback (pure C# over cached semicircles — ZERO COM calls).
            foreach (CachedCircleEdge visible in visibleSemicircles)
            {
                if (Math.Abs(visible.RadiusMm - slot.RadiusMm) > 0.05) continue;
                foreach (var targetInfo in slotTargetCircles)
                {
                    double[] targetCenter = targetInfo.Item2;
                    double dx = visible.CenterX - targetCenter[0];
                    double dy = visible.CenterY - targetCenter[1];
                    double dz = visible.CenterZ - targetCenter[2];
                    if (Math.Sqrt(dx * dx + dy * dy + dz * dz) <= 0.15)
                        return new VisibleSlotTarget { Slot = slot, ModelEdge = targetInfo.Item1, VisibleEdge = visible.Edge };
                }
            }
            return null;
        }

        private static bool TryAddArcSmartDimension(ModelDoc2 drawingModel, View view,
            Edge semicircleEdge, string callout, double textX, double textY)
        {
            if (drawingModel == null || view == null || semicircleEdge == null) return false;
            SelectionMgr selection = drawingModel.SelectionManager as SelectionMgr;
            if (selection == null) return false;
            drawingModel.ClearSelection2(true);
            SelectData selectData = selection.CreateSelectData();
            selectData.View = view;
            Entity arc = semicircleEdge as Entity;
            if (arc == null || (!view.SelectEntity(arc, false) && !arc.Select4(false, selectData))) return false;
            DisplayDimension dimension = drawingModel.AddDimension2(textX, textY, 0) as DisplayDimension;
            if (dimension == null) return false;

            // AddDimension2 on the selected semicircle creates SolidWorks' native
            // radius Smart Dimension. Override only its displayed text so the count
            // of semicircular ends and through condition follow the JIS callout.
            dimension.SetText((int)swDimensionTextParts_e.swDimensionTextAll, callout);
            return true;
        }

        private static void AddBlendRadiusDimensions(ModelDoc2 drawingModel, DrawingDoc drawing,
            List<FilletInfo> fillets, List<SlotInfo> slots, List<string> failures, string modelPath,
            ViewEdgeCache viewEdgeCache = null)
        {
            if (fillets == null || fillets.Count == 0) return;
            // Prefer blend faces identified from the final B-rep. If an imported
            // or unsupported blend face cannot be recovered, fall back to native
            // fillet feature edges and keep only edges that verify as circular arcs
            // with the feature radius.
            List<FilletInfo> geometric = fillets.Where(f => f != null && f.FeatureName == "Curved pocket blend" &&
                f.RadiusMm > 0 && f.TargetEdges != null && f.TargetEdges.Length > 0 &&
                !(slots ?? new List<SlotInfo>()).Any(slot => slot != null &&
                    slot.TargetEdges != null && f.TargetEdges.Any(edge => slot.TargetEdges.Contains(edge)))).ToList();
            List<FilletInfo> candidates = geometric.Count > 0 ? geometric : fillets
                .Where(f => f != null && f.RadiusMm > 0 && f.TargetEdges != null && f.TargetEdges.Length > 0)
                .ToList();
            if (candidates.Count == 0) return;

            var views = new List<View>();
            View sheet = drawing.GetFirstView() as View;
            View view = sheet == null ? null : sheet.GetNextView() as View;
            while (view != null)
            {
                int type = view.Type;
                if ((type == (int)swDrawingViewTypes_e.swDrawingStandardView ||
                     type == (int)swDrawingViewTypes_e.swDrawingProjectedView ||
                     type == (int)swDrawingViewTypes_e.swDrawingNamedView) && !views.Any(existing => existing.GetName2() == view.GetName2()))
                    views.Add(view);
                view = view.GetNextView() as View;
            }
            var dimensionViews = views.Where(IsDimensionView).ToList();

            // Pre-extract each fillet's valid partial circular target edges ONCE.
            // Eliminates the O(fillets * targetEdges * views * visibleEdges * 2) COM explosion!
            var filletArcsCache = new Dictionary<FilletInfo, List<Tuple<Edge, double[], double>>>();
            foreach (FilletInfo fillet in candidates)
            {
                var arcs = new List<Tuple<Edge, double[], double>>();
                foreach (object item in fillet.TargetEdges)
                {
                    Edge modelEdge = item as Edge;
                    double[] center;
                    double radius;
                    if (modelEdge != null && TryReadPartialCircle(modelEdge, out center, out radius) &&
                        Math.Abs(radius - fillet.RadiusMm) <= 0.05)
                        arcs.Add(Tuple.Create(modelEdge, center, radius));
                }
                filletArcsCache[fillet] = arcs;
            }

            var groups = candidates.GroupBy(f => Math.Round(f.RadiusMm, 2))
                .OrderBy(group => group.Key).ToList();
            foreach (var group in groups)
            {
                var unassigned = group.ToList();
                foreach (View candidateView in dimensionViews)
                {
                    if (unassigned.Count == 0) break;
                    List<CachedCircleEdge> partialCircles = viewEdgeCache != null
                        ? viewEdgeCache.Get(candidateView).PartialCircles
                        : ViewEdgeSnapshot.Build(candidateView, null).PartialCircles;
                    if (partialCircles == null || partialCircles.Count == 0) continue;

                    // Single pass: remember matched (FilletInfo, Edge) pairs so we don't scan twice!
                    var matched = new List<Tuple<FilletInfo, Edge>>();
                    foreach (FilletInfo f in unassigned)
                    {
                        Edge matchedEdge = FindVisibleBlendArc(candidateView, partialCircles, f, filletArcsCache[f]);
                        if (matchedEdge != null) matched.Add(Tuple.Create(f, matchedEdge));
                    }
                    if (matched.Count == 0) continue;
                    Array outline = candidateView.GetOutline() as Array;
                    if (outline == null || outline.Length < 4) continue;
                    double x0 = Convert.ToDouble(outline.GetValue(0), CultureInfo.InvariantCulture);
                    double y1 = Convert.ToDouble(outline.GetValue(3), CultureInfo.InvariantCulture);
                    double x1 = Convert.ToDouble(outline.GetValue(2), CultureInfo.InvariantCulture);
                    int quantity = matched.Count;
                    string callout = quantity > 1 ? quantity.ToString(CultureInfo.InvariantCulture) + "- R" : "R";
                    callout += group.Key.ToString("0.##", CultureInfo.InvariantCulture);
                    double textX = x0 + (x1 - x0) * 0.5;
                    double textY = y1 + Math.Max(0.004, (x1 - x0) * 0.035);
                    drawing.ActivateView(candidateView.GetName2());
                    if (!TryAddArcSmartDimension(drawingModel, candidateView, matched[0].Item2,
                        callout, textX, textY)) continue;

                    foreach (var pair in matched) unassigned.Remove(pair.Item1);
                }
                if (unassigned.Count > 0)
                    failures.Add(Path.GetFileName(modelPath) + ": could not place a Smart Dimension on " +
                        unassigned.Count.ToString(CultureInfo.InvariantCulture) + " blend(s) with radius R" +
                        group.Key.ToString("0.##", CultureInfo.InvariantCulture) + ".");
            }
            drawingModel.ClearSelection2(true);
        }

        private static Edge FindVisibleBlendArc(View view, List<CachedCircleEdge> partialCircles,
            FilletInfo fillet, List<Tuple<Edge, double[], double>> filletTargetArcs)
        {
            if (view == null || partialCircles == null || fillet == null || filletTargetArcs == null || filletTargetArcs.Count == 0) return null;
            foreach (var arcInfo in filletTargetArcs)
            {
                Edge corresponding = view.GetCorrespondingEntity(arcInfo.Item1) as Edge;
                if (corresponding != null)
                {
                    foreach (CachedCircleEdge visible in partialCircles)
                    {
                        if (Math.Abs(visible.RadiusMm - fillet.RadiusMm) <= 0.05 &&
                            object.Equals(visible.Edge, corresponding))
                            return visible.Edge;
                    }
                }
                // Pure C# fallback over pre-filtered partial circles — ZERO COM calls!
                double[] center = arcInfo.Item2;
                foreach (CachedCircleEdge visible in partialCircles)
                {
                    if (Math.Abs(visible.RadiusMm - fillet.RadiusMm) > 0.05) continue;
                    double dx = center[0] - visible.CenterX;
                    double dy = center[1] - visible.CenterY;
                    double dz = center[2] - visible.CenterZ;
                    if (Math.Sqrt(dx * dx + dy * dy + dz * dz) <= 0.15) return visible.Edge;
                }
            }
            return null;
        }

        private static bool IsPartialCircularEdge(Edge edge, double expectedRadiusMm)
        {
            double[] center;
            double radius;
            return TryReadPartialCircle(edge, out center, out radius) &&
                Math.Abs(radius - expectedRadiusMm) <= 0.05;
        }

        private static bool TryReadPartialCircle(Edge edge, out double[] centerMm, out double radiusMm)
        {
            centerMm = null;
            radiusMm = 0;
            if (edge == null) return false;
            Curve curve = null;
            try
            {
                curve = edge.GetCurve() as Curve;
                // Check IsCircle() BEFORE calling expensive GetCurveParams3()!
                if (curve == null || !curve.IsCircle()) return false;
                Array circle = curve.CircleParams as Array;
                if (circle == null || circle.Length < 7) return false;
                var trim = edge.GetCurveParams3();
                if (trim == null ||
                    Math.Abs(trim.UMaxValue - trim.UMinValue) < 0.05 ||
                    Math.Abs(trim.UMaxValue - trim.UMinValue) >= 2.0 * Math.PI - 0.05) return false;
                centerMm = new[]
                {
                    Convert.ToDouble(circle.GetValue(0), CultureInfo.InvariantCulture) * 1000.0,
                    Convert.ToDouble(circle.GetValue(1), CultureInfo.InvariantCulture) * 1000.0,
                    Convert.ToDouble(circle.GetValue(2), CultureInfo.InvariantCulture) * 1000.0
                };
                radiusMm = Convert.ToDouble(circle.GetValue(6), CultureInfo.InvariantCulture) * 1000.0;
                return true;
            }
            finally
            {
                if (curve != null) { try { Marshal.ReleaseComObject(curve); } catch { } }
            }
        }

        private static bool TryReadSemicircle(Edge edge, out double[] centerMm, out double radiusMm)
        {
            centerMm = null;
            radiusMm = 0;
            Curve curve = edge == null ? null : edge.GetCurve() as Curve;
            if (curve == null || !curve.IsCircle()) return false;
            Array circle = curve.CircleParams as Array;
            var trim = edge.GetCurveParams3();
            if (circle == null || circle.Length < 7 || trim == null ||
                Math.Abs(Math.Abs(trim.UMaxValue - trim.UMinValue) - Math.PI) > 0.08) return false;
            centerMm = new[]
            {
                Convert.ToDouble(circle.GetValue(0), CultureInfo.InvariantCulture) * 1000.0,
                Convert.ToDouble(circle.GetValue(1), CultureInfo.InvariantCulture) * 1000.0,
                Convert.ToDouble(circle.GetValue(2), CultureInfo.InvariantCulture) * 1000.0
            };
            radiusMm = Convert.ToDouble(circle.GetValue(6), CultureInfo.InvariantCulture) * 1000.0;
            return true;
        }

        private static void AddThreadHoleNotes(MathUtility mathUtility, ModelDoc2 drawingModel,
            DrawingDoc drawing, GeometryInfo geometry, List<HoleInfo> holes, List<string> failures, string modelPath,
            TransitionCache transitions)
        {
            var threadHoles = (holes ?? new List<HoleInfo>())
                .Where(hole => hole != null && hole.IsThreaded && hole.ThreadDiameter > 0 &&
                    hole.HasCenterLocation)
                .GroupBy(hole => string.Join("|", new[]
                {
                    Math.Round(hole.ThreadDiameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.ThreadTerminationDiameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                    Math.Round(hole.CenterX, 2).ToString("0.00", CultureInfo.InvariantCulture),
                    Math.Round(hole.CenterY, 2).ToString("0.00", CultureInfo.InvariantCulture),
                    Math.Round(hole.CenterZ, 2).ToString("0.00", CultureInfo.InvariantCulture)
                }))
                .Select(group => group.First())
                .ToList();
            if (threadHoles.Count == 0) return;

            var views = new List<View>();
            View sheetView = drawing.GetFirstView() as View;
            View candidate = sheetView?.GetNextView() as View;
            while (candidate != null)
            {
                int type = candidate.Type;
                if ((type == (int)swDrawingViewTypes_e.swDrawingStandardView ||
                     type == (int)swDrawingViewTypes_e.swDrawingProjectedView ||
                     type == (int)swDrawingViewTypes_e.swDrawingNamedView) && !views.Any(view => view.GetName2() == candidate.GetName2()))
                    views.Add(candidate);
                candidate = candidate.GetNextView() as View;
            }
            var reservedByView = new Dictionary<string, List<Tuple<double, double, double, double>>>(StringComparer.Ordinal);
            // Pre-cache per-view transforms, outlines, scales, and projected thread hole centers ONCE (O(H) instead of O(H^2) COM calls!).
            var viewTransforms = new Dictionary<string, Tuple<MathTransform, double[], double[], double>>(StringComparer.Ordinal);
            var projectedHolesByView = new Dictionary<string, Dictionary<HoleInfo, Tuple<double, double, double>>>(StringComparer.Ordinal);
            foreach (View view in views)
            {
                string vName = view.GetName2();
                MathTransform xform = view.ModelToViewTransform;
                double[] xfData = xform?.ArrayData as double[];
                double[] outlineArr = view.GetOutline() as double[];
                double scale = view.ScaleDecimal;
                viewTransforms[vName] = Tuple.Create(xform, xfData, outlineArr, scale);
                var projMap = new Dictionary<HoleInfo, Tuple<double, double, double>>();
                foreach (HoleInfo h in threadHoles)
                {
                    if (!IsFaceOnToHole(xfData, h)) continue;
                    double[] pt = ToSheetCoordinatesFast(xfData,
                        new[] { h.CenterX / 1000.0, h.CenterY / 1000.0, h.CenterZ / 1000.0 }, mathUtility, xform);
                    if (pt != null) projMap[h] = Tuple.Create(pt[0], pt[1], Math.Max(0, h.Diameter) / 2000.0 * scale);
                }
                projectedHolesByView[vName] = projMap;
            }
            string activeViewName = null;
            var labeledThreadHoles = new List<HoleInfo>();
            foreach (HoleInfo hole in threadHoles)
            {
                // Skip back-side opposite-same thread holes whose identical opposite partner was already labeled.
                int holeAxis = Math.Abs(hole.AxisDirectionX) >= 0.999 ? 0 : Math.Abs(hole.AxisDirectionY) >= 0.999 ? 1 : Math.Abs(hole.AxisDirectionZ) >= 0.999 ? 2 : -1;
                if (holeAxis >= 0 && labeledThreadHoles.Any(prev => AreOppositeSameHoles(geometry, holeAxis, prev, hole)))
                    continue;
                string label = "M" + hole.ThreadDiameter.ToString("0.##", CultureInfo.InvariantCulture);
                bool created = false;
                // Prefer the view looking directly into a blind threaded hole's opening when opposite views exist.
                var orderedViews = views
                    .Where(v => IsFaceOnToHole(viewTransforms[v.GetName2()].Item2, hole))
                    .OrderBy(v => IsBackSideBlindHole(geometry, viewTransforms[v.GetName2()].Item2, hole) ? 1 : 0);
                foreach (View view in orderedViews)
                {
                    string vName = view.GetName2();
                    var vInfo = viewTransforms[vName];
                    List<Tuple<double, double, double, double>> reserved;
                    if (!reservedByView.TryGetValue(vName, out reserved))
                    {
                        reserved = new List<Tuple<double, double, double, double>>();
                        reservedByView.Add(vName, reserved);
                    }
                    double[] placement = FindThreadNotePlacement(vInfo.Item3, vInfo.Item4, hole,
                        label, projectedHolesByView[vName], reserved);
                    if (placement == null) continue;
                    if (activeViewName != vName)
                    {
                        drawing.ActivateView(vName);
                        activeViewName = vName;
                    }
                    if (!AddThreadLabelWithoutLeader(drawingModel, label,
                        placement[0], placement[1], failures, modelPath)) continue;
                    reserved.Add(Tuple.Create(placement[2], placement[4], placement[3], placement[5]));
                    created = true;
                    labeledThreadHoles.Add(hole);
                    break;
                }
                if (!created)
                    failures.Add(Path.GetFileName(modelPath) + ": no face-on drawing view could place the " +
                        label + " note at a threaded hole.");
            }
            drawingModel.ClearSelection2(true);
        }

        private static bool AddThreadLabelWithoutLeader(ModelDoc2 drawingModel, string text,
            double x, double y, List<string> failures, string modelPath)
        {
            drawingModel.ClearSelection2(true);
            Note note = drawingModel.InsertNote(text) as Note;
            if (note == null)
            {
                failures.Add(Path.GetFileName(modelPath) + ": could not create thread note " + text + ".");
                return false;
            }
            Annotation annotation = note.GetAnnotation() as Annotation;
            if (annotation == null) return false;
            annotation.SetPosition(x, y, 0);
            int result = annotation.SetLeader3((int)swLeaderStyle_e.swNO_LEADER,
                (int)swLeaderSide_e.swLS_SMART, false, false, false, false);
            if (result != 0)
            {
                failures.Add(Path.GetFileName(modelPath) + ": SolidWorks could not set No Leader on thread note " + text +
                    " (error " + result + ").");
                return false;
            }
            return true;
        }

        private static bool HasMatchingHiddenTargetEdge(HoleInfo hole, double diameter)
        {
            Edge targetEdge = hole?.TargetEdge as Edge;
            if (targetEdge == null || diameter <= 0) return false;
            Curve curve = null;
            try
            {
                curve = targetEdge.GetCurve() as Curve;
                if (curve == null || !curve.IsCircle()) return false;
                Array circle = curve.CircleParams as Array;
                if (circle == null || circle.Length < 7) return false;
                double radiusMm = Convert.ToDouble(circle.GetValue(6), CultureInfo.InvariantCulture) * 1000.0;
                return Math.Abs(radiusMm - diameter / 2.0) <= 0.05;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (curve != null)
                {
                    try { Marshal.ReleaseComObject(curve); } catch { }
                }
            }
        }

        private static bool TryAddSmartDiameterDimension(ModelDoc2 drawingModel, View view,
            List<CachedCircleEdge> completeCircles, HoleInfo hole, double diameter, string prefix, string suffix,
            double textX, double textY, string threadCallout, string below, bool allowHiddenTargetEdge = false)
        {
            double expectedRadius = diameter / 2.0;
            SelectionMgr selection = drawingModel.SelectionManager as SelectionMgr;
            if (selection == null) return false;
            SelectData data = selection.CreateSelectData();
            data.View = view;

            bool ApplyDimensionFormatting(DisplayDimension display)
            {
                if (display == null) return false;
                if (threadCallout != null)
                {
                    display.SetText((int)swDimensionTextParts_e.swDimensionTextAll, threadCallout);
                    if (below != null) display.SetLowerText(below);
                    return true;
                }
                // SetText replaces the existing prefix, including the native diameter symbol.
                if (display.Type2 == (int)swDimensionType_e.swDiameterDimension)
                    display.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, prefix + "<MOD-DIAM>");
                else if (!string.IsNullOrEmpty(prefix))
                    display.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, prefix);
                if (!string.IsNullOrEmpty(suffix))
                    display.SetText((int)swDimensionTextParts_e.swDimensionTextSuffix, suffix);
                if (below != null)
                    display.SetLowerText(below);
                int precision = 0;
                while (precision < 3 && Math.Abs(diameter - Math.Round(diameter, precision)) > 0.0005)
                    precision++;
                try { display.SetPrecision2(precision, -1, -1, -1); } catch { }
                return true;
            }

            if (completeCircles != null && completeCircles.Count > 0)
            {
                foreach (CachedCircleEdge c in completeCircles)
                {
                    if (Math.Abs(c.RadiusMm - expectedRadius) > 0.05) continue;
                    double dot = Math.Abs(c.AxisX * hole.AxisDirectionX + c.AxisY * hole.AxisDirectionY + c.AxisZ * hole.AxisDirectionZ);
                    if (dot < 0.999) continue;
                    double dx = c.CenterX - hole.CenterX, dy = c.CenterY - hole.CenterY, dz = c.CenterZ - hole.CenterZ;
                    double cx = dy * hole.AxisDirectionZ - dz * hole.AxisDirectionY;
                    double cy = dz * hole.AxisDirectionX - dx * hole.AxisDirectionZ;
                    double cz = dx * hole.AxisDirectionY - dy * hole.AxisDirectionX;
                    if (Math.Sqrt(cx * cx + cy * cy + cz * cz) > 0.10) continue;

                    drawingModel.ClearSelection2(true);
                    if (!((Entity)(object)c.Edge).Select4(false, data)) continue;
                    DisplayDimension display = drawingModel.AddDimension2(textX, textY, 0) as DisplayDimension;
                    if (ApplyDimensionFormatting(display)) return true;
                }
            }

            // Fallback for hidden (dashed) back-side holes in swHIDDEN_GREYED mode when
            // GetVisibleEntities2 omits occluded circular edges: bind directly via TargetEdge.
            if (allowHiddenTargetEdge && HasMatchingHiddenTargetEdge(hole, diameter))
            {
                Edge targetEdge = hole.TargetEdge as Edge;
                Entity viewEntity = null;
                try { viewEntity = view.GetCorrespondingEntity(targetEdge) as Entity; } catch { }
                Entity[] candidates = viewEntity != null
                    ? new[] { viewEntity, (Entity)(object)targetEdge }
                    : new[] { (Entity)(object)targetEdge };
                foreach (Entity ent in candidates)
                {
                    if (ent == null) continue;
                    drawingModel.ClearSelection2(true);
                    bool selected = false;
                    try { selected = view.SelectEntity(ent, false); } catch { }
                    if (!selected)
                    {
                        try { selected = ent.Select4(false, data); } catch { }
                    }
                    if (!selected) continue;
                    DisplayDimension display = drawingModel.AddDimension2(textX, textY, 0) as DisplayDimension;
                    if (ApplyDimensionFormatting(display)) return true;
                }
            }

            return false;
        }

        private static string HoleCalloutKey(HoleInfo hole)
        {
            if (hole.IsThreaded && hole.IsThrough && hole.ThreadDiameter > 0 &&
                hole.ThreadTerminationDiameter <= 0 && !hole.IsCounterbore && !hole.IsCountersink)
                return "MetricThru|" + hole.ThreadDiameter.ToString("0.##", CultureInfo.InvariantCulture);
            return string.Join("|", new[]
            {
                hole.IsThreaded.ToString(), hole.IsCounterbore.ToString(), hole.IsCountersink.ToString(),
                hole.IsThrough.ToString(), hole.IsBlind.ToString(),
                Math.Round(hole.Diameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.Depth, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.CounterboreDiameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.CounterboreDepth, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.CountersinkDiameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.CountersinkAngle, 1).ToString("0.0", CultureInfo.InvariantCulture),
                Math.Round(hole.ThreadDiameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                Math.Round(hole.ThreadTerminationDiameter, 2).ToString("0.00", CultureInfo.InvariantCulture),
                hole.ThreadClass ?? string.Empty
            });
        }

        private static double[] FindThreadNotePlacement(double[] outline, double viewScale,
            HoleInfo hole, string text, Dictionary<HoleInfo, Tuple<double, double, double>> projectedHoles,
            List<Tuple<double, double, double, double>> reserved)
        {
            Tuple<double, double, double> centerInfo;
            if (outline == null || outline.Length < 4 || projectedHoles == null ||
                !projectedHoles.TryGetValue(hole, out centerInfo)) return null;

            double x0 = outline[0];
            double y0 = outline[1];
            double x1 = outline[2];
            double y1 = outline[3];
            double centerX = centerInfo.Item1;
            double centerY = centerInfo.Item2;
            double radius = Math.Max(0, hole.Diameter) / 2000.0 * viewScale;
            const double edgeClearance = 0.00045;
            double textWidth = Math.Max(0.0045, text.Length * 0.00125);
            const double textHeight = 0.0028;
            var otherCenters = new List<Tuple<double, double, double>>(projectedHoles.Count);
            foreach (var kv in projectedHoles)
            {
                HoleInfo other = kv.Key;
                if (object.ReferenceEquals(other, hole) ||
                    (Math.Abs(other.CenterX - hole.CenterX) < 0.01 &&
                     Math.Abs(other.CenterY - hole.CenterY) < 0.01 &&
                     Math.Abs(other.CenterZ - hole.CenterZ) < 0.01)) continue;
                otherCenters.Add(kv.Value);
            }

            double bestScore = double.PositiveInfinity;
            double[] best = null;
            // Start just outside the hole rim. Move farther only when that
            // closest placement collides with another hole, note, or sheet edge.
            var directions = new[]
            {
                Tuple.Create(1, 0), Tuple.Create(-1, 0),
                Tuple.Create(0, 1), Tuple.Create(0, -1)
            };
            foreach (double extraClearance in new[] { 0.0, 0.0005, 0.0010, 0.0018, 0.0028 })
            foreach (Tuple<int, int> direction in directions)
            {
                int horizontalSign = direction.Item1;
                int verticalSign = direction.Item2;
                double offset = radius + edgeClearance + extraClearance;
                double textX = centerX + horizontalSign * offset;
                double textY = centerY + verticalSign * offset;
                double left = horizontalSign >= 0 ? textX : textX - textWidth;
                double right = left + textWidth;
                double bottom = textY - textHeight / 2.0;
                double top = textY + textHeight / 2.0;
                double score = extraClearance * 1000.0;
                const double margin = 0.0008;
                double overflow = Math.Max(0, x0 + margin - left) + Math.Max(0, right - x1 + margin) +
                    Math.Max(0, y0 + margin - bottom) + Math.Max(0, top - y1 + margin);
                if (overflow > 0) score += 100 + overflow * 1000;

                foreach (Tuple<double, double, double> other in otherCenters)
                {
                    double dx = other.Item1 < left ? left - other.Item1 : other.Item1 > right ? other.Item1 - right : 0;
                    double dy = other.Item2 < bottom ? bottom - other.Item2 : other.Item2 > top ? other.Item2 - top : 0;
                    double clearance = other.Item3 + 0.0008;
                    if (dx * dx + dy * dy < clearance * clearance) score += 25;
                }
                foreach (Tuple<double, double, double, double> box in reserved)
                    if (left < box.Item3 && right > box.Item1 && bottom < box.Item4 && top > box.Item2)
                        score += 1000;

                if (score < bestScore)
                {
                    bestScore = score;
                    best = new[] { textX, textY, left, bottom, right, top };
                }
            }
            return best;
        }

        private static string FormatHoleCallout(HoleInfo hole, int count)
        {
            string prefix = count > 1 ? count.ToString(CultureInfo.InvariantCulture) + "- " : string.Empty;
            if (hole.IsThreaded)
            {
                string thread = string.IsNullOrWhiteSpace(hole.ThreadClass)
                    ? "THREAD " + UAD.JIS.Dimensions.JISDimensionRules.FormatDiameter(
                        hole.ThreadDiameter > 0 ? hole.ThreadDiameter : hole.Diameter)
                    : hole.ThreadClass;
                return prefix + thread + (hole.ThreadDepth > 0
                    ? " DEPTH " + hole.ThreadDepth.ToString("0.##", CultureInfo.InvariantCulture)
                    : hole.IsThrough ? " THRU" : string.Empty);
            }

            string diameter = UAD.JIS.Dimensions.JISDimensionRules.FormatDiameter(hole.Diameter);
            string extent = hole.IsThrough ? " THRU" : hole.IsBlind && hole.Depth > 0
                ? " DEPTH " + hole.Depth.ToString("0.##", CultureInfo.InvariantCulture)
                : string.Empty;
            if (hole.IsCounterbore)
                return prefix + diameter + extent + "; C'BORE " +
                    UAD.JIS.Dimensions.JISDimensionRules.FormatDiameter(hole.CounterboreDiameter) +
                    " x " + hole.CounterboreDepth.ToString("0.##", CultureInfo.InvariantCulture) + " DEEP";
            if (hole.IsCountersink)
                return prefix + diameter + extent + "; CSK " +
                    UAD.JIS.Dimensions.JISDimensionRules.FormatDiameter(hole.CountersinkDiameter) +
                    " x " + hole.CountersinkAngle.ToString("0.#", CultureInfo.InvariantCulture) + "°";
            return prefix + diameter + extent;
        }

        private static void BeginSheetSketch(DrawingDoc drawing, ModelDoc2 drawingModel, string sheetName)
        {
            drawing.EditSheet();
            drawingModel.ClearSelection2(true);
            bool selected = drawingModel.Extension.SelectByID2(sheetName, "SHEET", 0, 0, 0, false, 0, null, 0);
            if (!selected)
                throw new InvalidOperationException("Could not select drawing sheet " + sheetName + " for sheet annotations.");
            drawing.EditSketch();
        }

        private static void EndSheetSketch(DrawingDoc drawing)
        {
            drawing.EditSketch();
            drawing.EditSheet();
        }

        private static bool IsA3Landscape(double width, double height)
        {
            return width >= 0.400 && height >= 0.280 && width > height;
        }

        private static bool IsC10ReferencePart(string path)
        {
            // Accept "C10", "C10_Rev2", "C10-v2", "C10A" etc.
            // but NOT "C100", "C101" (next char must be non-alphanumeric or end-of-string).
            string name = Path.GetFileNameWithoutExtension(path) ?? string.Empty;
            if (!name.StartsWith("C10", StringComparison.OrdinalIgnoreCase)) return false;
            if (name.Length == 3) return true;
            char next = name[3];
            return !char.IsLetterOrDigit(next);
        }

        private static void ArrangeC10Views(DrawingDoc drawing, string modelPath)
        {
            // C10 is an imported part with a customized default orientation.
            // Create explicit model views so SolidWorks does not leave the
            // projected views unnamed or dependent on the default orientation.
            View holeView = drawing.CreateDrawViewFromModelView3(
                modelPath, "*Right", 0.100, 0.232, 0) as View;
            View sideView = drawing.CreateDrawViewFromModelView3(
                modelPath, "*Front", 0.100, 0.151, 0) as View;
            View isometric = drawing.CreateDrawViewFromModelView3(
                modelPath, "*Isometric", 0.040, 0.080, 0) as View;
            if (holeView == null || sideView == null)
                throw new InvalidOperationException("The C10 reference views were not created by SolidWorks.");

            SetC10View(holeView, 0.100, 0.232, Math.PI / 2.0);
            SetC10View(sideView, 0.100, 0.151, Math.PI / 2.0);
            sideView.SetDisplayMode((int)swDisplayMode_e.swHIDDEN);
            if (isometric != null)
            {
                isometric.UseSheetScale = 0;
                isometric.UseParentScale = false;
                isometric.ScaleDecimal = 1.50;
            }
        }

        private static void SetC10View(View view, double x, double y, double angleRadians)
        {
            view.UseSheetScale = 0;
            view.UseParentScale = false;
            view.ScaleDecimal = 2.0;
            view.Angle = angleRadians;
            view.Position = new double[] { x, y, 0 };
        }

        private static void CreateC10ReferenceDetails(ISldWorks app, DrawingDoc drawing,
            ModelDoc2 drawingModel, string modelPath, List<string> failures)
        {
            const double frameLeft = 0.007;
            const double frameRight = 0.203;
            const double frameBottom = 0.007;
            const double frameTop = 0.290;

            ModelDoc2 source = app.GetOpenDocumentByName(modelPath) as ModelDoc2;
            string counterboreCallout = null;
            if (source != null)
            {
                GeometryInfo geometry = new GeometryInfo();
                new HoleAnalyzer().Analyze(source, geometry);
                var boreGroup = geometry.Holes.Where(h => h.IsCounterbore)
                    .GroupBy(h => Math.Round(h.Diameter, 2)).OrderByDescending(g => g.Count()).FirstOrDefault();
                if (boreGroup != null)
                    counterboreCallout = UAD.JIS.Dimensions.JISDimensionRules.FormatCounterbore(boreGroup.Count(), boreGroup.Key);
            }

            drawing.ActivateSheet("Sheet1");
            BeginSheetSketch(drawing, drawingModel, "Sheet1");
            CreateSheetLine(drawingModel, frameLeft, frameBottom, frameRight, frameBottom);
            CreateSheetLine(drawingModel, frameRight, frameBottom, frameRight, frameTop);
            CreateSheetLine(drawingModel, frameRight, frameTop, frameLeft, frameTop);
            CreateSheetLine(drawingModel, frameLeft, frameTop, frameLeft, frameBottom);

            // A4 zone divisions and registration marks from the C10 reference frame.
            foreach (double x in new[] { 0.056, 0.105, 0.154 })
            {
                CreateSheetLine(drawingModel, x, frameTop - 0.003, x, frameTop + 0.003);
                CreateSheetLine(drawingModel, x, frameBottom - 0.003, x, frameBottom + 0.003);
            }
            foreach (double y in new[] { 0.078, 0.149, 0.220 })
            {
                CreateSheetLine(drawingModel, frameLeft - 0.003, y, frameLeft + 0.003, y);
                CreateSheetLine(drawingModel, frameRight - 0.003, y, frameRight + 0.003, y);
            }

            // Outer datum and ordinate dimensions around the two projected views.
            const double viewLeft = 0.065;
            const double mainBottom = 0.217;
            const double mainTop = 0.247;
            const double mainCenter = 0.232;
            const double dimY = 0.193;
            double[] stations = { 0.065, 0.077, 0.123, 0.135 };
            string[] labels = { "0", "6", "29", "35" };
            for (int i = 0; i < stations.Length; i++)
            {
                CreateSheetLine(drawingModel, stations[i], mainBottom, stations[i], dimY + 0.002);
                if (i < stations.Length - 1)
                {
                    CreateSheetLine(drawingModel, stations[i], dimY, stations[i + 1], dimY);
                    DrawDimensionArrow(drawingModel, stations[i], dimY, 0);
                }
                if (i == stations.Length - 1) DrawDimensionArrow(drawingModel, stations[i], dimY, Math.PI);
            }

            // Main-view vertical ordinates: overall height and hole row location.
            double[] dimX = { 0.051, 0.043 };
            double[] dimFromY = { mainCenter, mainBottom };
            double[] dimText = { 0.052, 0.044 };
            string[] verticalLabels = { "7.5", "15" };
            for (int i = 0; i < dimX.Length; i++)
            {
                CreateSheetLine(drawingModel, viewLeft, mainTop, dimX[i] - 0.002, mainTop);
                CreateSheetLine(drawingModel, viewLeft, dimFromY[i], dimX[i] - 0.002, dimFromY[i]);
                CreateSheetLine(drawingModel, dimX[i], dimFromY[i], dimX[i], mainTop);
                DrawDimensionArrow(drawingModel, dimX[i], dimFromY[i], Math.PI / 2.0);
                DrawDimensionArrow(drawingModel, dimX[i], mainTop, -Math.PI / 2.0);
            }

            // Thickness dimension on the lower projected view (15.43 +/- 0.02).
            const double sideBottom = 0.1356;
            const double sideTop = 0.1664;
            const double sideDimX = 0.051;
            CreateSheetLine(drawingModel, viewLeft, sideBottom, sideDimX - 0.002, sideBottom);
            CreateSheetLine(drawingModel, viewLeft, sideTop, sideDimX - 0.002, sideTop);
            CreateSheetLine(drawingModel, sideDimX, sideBottom, sideDimX, sideTop);
            DrawDimensionArrow(drawingModel, sideDimX, sideBottom, Math.PI / 2.0);
            DrawDimensionArrow(drawingModel, sideDimX, sideTop, -Math.PI / 2.0);

            // Surface texture check marks similar to the reference's 1.6 and 3.2 symbols.
            CreateSheetLine(drawingModel, 0.091, 0.169, 0.093, 0.166);
            CreateSheetLine(drawingModel, 0.093, 0.166, 0.097, 0.174);
            CreateSheetLine(drawingModel, 0.162, 0.111, 0.164, 0.108);
            CreateSheetLine(drawingModel, 0.164, 0.108, 0.168, 0.116);

            // The STEP has no editable chamfer feature; use the reference callout
            // location and a sheet leader so it remains visible on the imported part.
            CreateSheetLine(drawingModel, 0.135, 0.166, 0.145, 0.170);
            CreateSheetLine(drawingModel, 0.145, 0.170, 0.166, 0.176);
            DrawDimensionArrow(drawingModel, 0.135, 0.166, Math.Atan2(0.004, 0.010));

            // Add the counterbore leader to the same sheet sketch as the frame lines;
            // this avoids drawing-view edge attachment failures on imported STEP parts.
            if (counterboreCallout != null)
            {
                CreateSheetLine(drawingModel, 0.125, 0.270, 0.078, 0.236);
                DrawDimensionArrow(drawingModel, 0.078, 0.236,
                    Math.Atan2(0.270 - 0.236, 0.125 - 0.078));
            }

            // Exit the sheet sketch before inserting drawing annotations.
            EndSheetSketch(drawing);

            // C10 title block, tolerance table, material and general drawing notes.
            DrawC10TitleBlock(drawing, drawingModel);

            for (int i = 0; i < stations.Length; i++)
                AddSheetNote(drawingModel, labels[i], stations[i] - 0.0015, dimY - 0.007);
            for (int i = 0; i < dimX.Length; i++)
                AddSheetNote(drawingModel, verticalLabels[i], dimText[i] - 0.003, (mainTop + dimFromY[i]) / 2.0);

            AddSheetNote(drawingModel, "15.43 +/- 0.02", 0.034, 0.148);
            AddSheetNote(drawingModel, "1.6", 0.091, 0.169);
            AddSheetNote(drawingModel, "3.2", 0.163, 0.112);
            AddSheetNote(drawingModel, "(1.6)", 0.163, 0.096);
            AddSheetNote(drawingModel, "General Chamfering 0.5\n(MQA Must Check)\nOther dim follow 3D DWG", 0.043, 0.067);
            AddSheetNote(drawingModel, "A4, Ver03", 0.0075, 0.291);
            AddSheetNote(drawingModel, "3", 0.057, 0.291);
            AddSheetNote(drawingModel, "2", 0.104, 0.291);
            AddSheetNote(drawingModel, "1", 0.153, 0.291);
            AddSheetNote(drawingModel, "C", 0.204, 0.219);
            AddSheetNote(drawingModel, "B", 0.204, 0.148);
            AddSheetNote(drawingModel, "A", 0.204, 0.077);

            if (source != null)
            {
                GeometryInfo geometry = new GeometryInfo();
                new ChamferAnalyzer().Analyze(source, geometry);
                if (counterboreCallout != null) AddSheetNote(drawingModel, counterboreCallout, 0.091, 0.270);
                else failures.Add("C10: no topology-verified counterbore was available for the reference callout.");

                AddSheetNote(drawingModel, "C0.3 Around", 0.168, 0.176);
            }
        }

        private static void DrawC10TitleBlock(DrawingDoc drawing, ModelDoc2 drawingModel)
        {
            const double x0 = 0.057, x1 = 0.090, x2 = 0.145, x3 = 0.176, x4 = 0.202;
            const double y0 = 0.007, y1 = 0.025, y2 = 0.043, y3 = 0.061, y4 = 0.074, y5 = 0.088;
            BeginSheetSketch(drawing, drawingModel, "Sheet1");
            CreateSheetLine(drawingModel, x0, y0, x4, y0);
            CreateSheetLine(drawingModel, x4, y0, x4, y5);
            CreateSheetLine(drawingModel, x4, y5, x0, y5);
            CreateSheetLine(drawingModel, x0, y5, x0, y0);
            foreach (double x in new[] { x1, x2, x3 }) CreateSheetLine(drawingModel, x, y0, x, y5);
            foreach (double y in new[] { y1, y2, y3, y4 }) CreateSheetLine(drawingModel, x0, y, x4, y);

            const double tolBottom = 0.088, tolTop = 0.132;
            CreateSheetLine(drawingModel, x3, tolBottom, x4, tolBottom);
            CreateSheetLine(drawingModel, x4, tolBottom, x4, tolTop);
            CreateSheetLine(drawingModel, x4, tolTop, x3, tolTop);
            CreateSheetLine(drawingModel, x3, tolTop, x3, tolBottom);
            double[] rows = { 0.0935, 0.099, 0.1045, 0.110, 0.1155, 0.121, 0.1265 };
            foreach (double y in rows) CreateSheetLine(drawingModel, x3, y, x4, y);
            CreateSheetLine(drawingModel, 0.194, tolBottom, 0.194, tolTop);

            EndSheetSketch(drawing);

            var tb = TitleBlockConfig.Current;
            AddSheetNote(drawingModel, "SUB. DESIGNED BY\n-", x0 + 0.002, y5 - 0.004);
            AddSheetNote(drawingModel, "CHANGED BY\n-", x1 + 0.002, y5 - 0.004);
            AddSheetNote(drawingModel, "CHECKED BY " + tb.CheckerBadge + "\n" + tb.Checker, x2 + 0.002, y5 - 0.004);
            AddSheetNote(drawingModel, "2ND APPROVED BY", x3 + 0.001, y5 - 0.004);
            AddSheetNote(drawingModel, "1ST APPROVED BY " + tb.Approver1stDate + "\n" + tb.Approver1st, x0 + 0.002, y4 - 0.003);
            AddSheetNote(drawingModel, "REVISION NOTE", x1 + 0.002, y4 - 0.003);
            AddSheetNote(drawingModel, "DESIGNED BY " + tb.DesignerBadge + "\n" + tb.Designer, x0 + 0.002, y3 - 0.003);
            AddSheetNote(drawingModel, "DATE 10/31/2024 | REV 001", x1 + 0.002, y3 - 0.003);
            AddSheetNote(drawingModel, "PARTS NO.\n" + tb.DefaultPartsNo, x1 + 0.002, y2 - 0.003);
            AddSheetNote(drawingModel, "MTRL INDIC.\n" + tb.DefaultMaterial, x1 + 0.002, y1 - 0.003);
            AddSheetNote(drawingModel, "THICK. DIA.\n-", x2 + 0.002, y1 - 0.003);
            AddSheetNote(drawingModel, "HEAT. TRT.\n-", x2 + 0.002, y2 - 0.003);
            AddSheetNote(drawingModel, "SURF. TRT.\n-", x2 + 0.002, y3 - 0.003);
            AddSheetNote(drawingModel, "PARTS NAME\nH84 PG UNIT CHECKER M", x1 + 0.002, y0 + 0.002);
            AddSheetNote(drawingModel, "PROJECTION\n3RD ANGLE", x3 + 0.001, y4 - 0.003);
            AddSheetNote(drawingModel, "SCALE 2:1\nPAGE 1/1", x3 + 0.001, y2 - 0.003);
            AddSheetNote(drawingModel, tb.Company, x3 + 0.004, y1 - 0.003);
            AddSheetNote(drawingModel, "MAS.", x3 + 0.001, y0 + 0.002);
            AddSheetNote(drawingModel, "TOL.CLS:F", x3 + 0.001, tolTop - 0.003);

            string[] rangeLabels = { "x<=3", "3<x<=6", "6<x<=30", "30<x<=120", "120<x<=400", "400<x<=1000", "1000<x<=2000", "2000<x<=4000" };
            string[] tolerances = { "0.05", "0.05", "0.1", "0.15", "0.2", "0.3", "0.5", "-" };
            AddSheetNote(drawingModel, "DIMENSION", x3 + 0.001, tolTop - 0.010);
            AddSheetNote(drawingModel, "x", 0.195, tolTop - 0.010);
            AddSheetNote(drawingModel, "+/-", x4 - 0.006, tolTop - 0.010);
            for (int i = 0; i < rangeLabels.Length; i++)
            {
                double y = tolTop - 0.014 - (i * 0.0055);
                AddSheetNote(drawingModel, rangeLabels[i], x3 + 0.001, y);
                AddSheetNote(drawingModel, tolerances[i], 0.195, y);
            }
        }

        private static void DrawDimensionArrow(ModelDoc2 drawingModel, double x, double y, double direction)
        {
            const double length = 0.0015;
            const double spread = 0.00055;
            double dx = Math.Cos(direction), dy = Math.Sin(direction);
            double px = -dy, py = dx;
            CreateSheetLine(drawingModel, x, y, x + dx * length + px * spread, y + dy * length + py * spread);
            CreateSheetLine(drawingModel, x, y, x + dx * length - px * spread, y + dy * length - py * spread);
        }

        private static string FormatOverallLength(double valueMm)
        {
            double wholeMillimetres = Math.Round(valueMm);
            return Math.Abs(valueMm - wholeMillimetres) <= 0.25
                ? wholeMillimetres.ToString("0", CultureInfo.InvariantCulture)
                : valueMm.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static void ApplyJisDocumentProperties(ModelDoc2 drawingModel, List<string> failures)
        {
            ModelDocExtension extension = drawingModel.Extension;
            DrawingDoc drawing = drawingModel as DrawingDoc;
            Sheet sheet = drawing?.GetCurrentSheet() as Sheet;
            Array sheetProperties = sheet?.GetProperties2() as Array;
            if (sheet != null && sheetProperties != null && sheetProperties.Length >= 8)
            {
                sheet.SetProperties2(
                    Convert.ToInt32(sheetProperties.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToInt32(sheetProperties.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToDouble(sheetProperties.GetValue(2), CultureInfo.InvariantCulture),
                    Convert.ToDouble(sheetProperties.GetValue(3), CultureInfo.InvariantCulture),
                    JISStandard.UsesFirstAngleProjection,
                    Convert.ToDouble(sheetProperties.GetValue(5), CultureInfo.InvariantCulture),
                    Convert.ToDouble(sheetProperties.GetValue(6), CultureInfo.InvariantCulture),
                    Convert.ToBoolean(sheetProperties.GetValue(7), CultureInfo.InvariantCulture));

                Array verified = sheet.GetProperties2() as Array;
                if (verified == null || verified.Length < 5 ||
                    Convert.ToBoolean(verified.GetValue(4), CultureInfo.InvariantCulture) != JISStandard.UsesFirstAngleProjection)
                    throw new InvalidOperationException("SolidWorks did not apply JIS third-angle projection to the drawing sheet.");
            }
            else
            {
                throw new InvalidOperationException("Could not verify the JIS projection method for the drawing sheet.");
            }

            int noDetailOption = (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified;
            bool standardSet = extension.SetUserPreferenceInteger(
                (int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard,
                noDetailOption, (int)swDetailingStandard_e.swDetailingStandardJIS);
            bool unitsSet = extension.SetUserPreferenceInteger(
                (int)swUserPreferenceIntegerValue_e.swUnitSystem,
                noDetailOption, (int)swUnitSystem_e.swUnitSystem_MMGS);
            bool linearUnitSet = extension.SetUserPreferenceInteger(
                (int)swUserPreferenceIntegerValue_e.swUnitsLinear,
                noDetailOption, (int)swLengthUnit_e.swMM);
            bool noteTextSet = extension.SetUserPreferenceDouble(
                (int)swUserPreferenceDoubleValue_e.swDetailingNoteFontHeight,
                noDetailOption, 0.0018);
            bool dimensionTextSet = extension.SetUserPreferenceDouble(
                (int)swUserPreferenceDoubleValue_e.swDetailingDimFontHeight,
                noDetailOption, 0.0018);

            if (!standardSet)
                failures.Add("SolidWorks did not accept JIS as the drawing's overall detailing standard.");
            if (!unitsSet || !linearUnitSet)
                failures.Add("SolidWorks did not accept millimetres as the drawing unit system.");
            if (!noteTextSet || !dimensionTextSet)
                failures.Add("SolidWorks kept its default drawing text height; generated notes may need resizing.");
        }

        private static void AddJisCenterMarks(ModelDoc2 drawingModel, JISSheetLayout layout)
        {
            double centerX = (layout.FrameLeft + layout.FrameRight) / 2.0;
            double centerY = (layout.FrameBottom + layout.FrameTop) / 2.0;
            const double markHalfLength = 0.004;
            CreateSheetLine(drawingModel, centerX, layout.FrameBottom - markHalfLength,
                centerX, layout.FrameBottom + markHalfLength);
            CreateSheetLine(drawingModel, centerX, layout.FrameTop - markHalfLength,
                centerX, layout.FrameTop + markHalfLength);
            CreateSheetLine(drawingModel, layout.FrameLeft - markHalfLength, centerY,
                layout.FrameLeft + markHalfLength, centerY);
            CreateSheetLine(drawingModel, layout.FrameRight - markHalfLength, centerY,
                layout.FrameRight + markHalfLength, centerY);
        }

        private static bool IsStepPath(string path)
        {
            string extension = Path.GetExtension(path);
            return string.Equals(extension, ".step", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".stp", StringComparison.OrdinalIgnoreCase);
        }

        private static ModelDoc2 ImportStepPart(ISldWorks app, string path, string outputDirectory)
        {
            int errors = 0;
            int interconnect = (int)swUserPreferenceToggle_e.swMultiCAD_Enable3DInterconnect;
            bool restoreInterconnect = app.GetUserPreferenceToggle(interconnect);
            ModelDoc2 model;
            try
            {
                if (restoreInterconnect) app.SetUserPreferenceToggle(interconnect, false);
                model = app.LoadFile4(path, "r", app.GetImportFileData(path), ref errors) as ModelDoc2;
            }
            finally
            {
                if (restoreInterconnect) app.SetUserPreferenceToggle(interconnect, true);
            }
            if (model == null || model.GetType() != (int)swDocumentTypes_e.swDocPART)
                throw new InvalidOperationException("STEP must import as a SolidWorks part (error " + errors + "): " + path);

            // Persist the native model next to the drawing's output folder.
            // A drawing needs this reference after the original session ends.
            string referenceId = Guid.NewGuid().ToString("N");
            string folder = Path.Combine(outputDirectory, "STEP References", referenceId);
            Directory.CreateDirectory(folder);
            string reference = Path.Combine(folder,
                Path.GetFileNameWithoutExtension(path) + "_UAD_" + referenceId.Substring(0, 12) + ".SLDPRT");
            int warnings = 0;
            errors = 0;
            if (!model.Extension.SaveAs3(reference, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings) ||
                errors != 0 || !File.Exists(reference) ||
                !string.Equals(model.GetPathName(), reference, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Could not save the imported STEP drawing reference (error " + errors + "): " + reference);
            return model;
        }
        private static ModelDoc2 EnsurePartIsOpen(ISldWorks app, string modelPath)
        {
            ModelDoc2 source = app.GetOpenDocumentByName(modelPath) as ModelDoc2;
            if (source != null) return source;
            int errors = 0;
            int warnings = 0;
            source = app.OpenDoc6(modelPath, 1, 1, "", ref errors, ref warnings) as ModelDoc2;
            if (source == null || errors != 0)
                throw new InvalidOperationException("SolidWorks could not open the part file (error " + errors + "): " + modelPath);
            return source;
        }

        private static void AddSheetNote(ModelDoc2 drawingModel, string text, double x, double y)
        {
            drawingModel.ClearSelection2(true);
            Note note = drawingModel.InsertNote(text) as Note;
            if (note == null) return;
            Annotation annotation = note.GetAnnotation() as Annotation;
            if (annotation != null) annotation.SetPosition(x, y, 0);
        }

        private static bool IsDimensionView(View view)
        {
            if (view == null) return false;
            int type = view.Type;
            if (type == (int)swDrawingViewTypes_e.swDrawingStandardView ||
                type == (int)swDrawingViewTypes_e.swDrawingProjectedView) return true;
            if (type != (int)swDrawingViewTypes_e.swDrawingNamedView) return false;
            switch (view.GetOrientationName())
            {
                case "*Front":
                case "*Back":
                case "*Top":
                case "*Bottom":
                case "*Left":
                case "*Right":
                    return true;
                default:
                    return false;
            }
        }

        private static View FindMainDrawingView(DrawingDoc drawing, GeometryInfo geometry = null, CylinderInfo cachedTurningAxis = null)
        {
            var views = new List<Tuple<View, double>>();
            View view = drawing.GetFirstView() as View;
            while (view != null)
            {
                string name = view.GetName2();
                if (IsDimensionView(view))
                {
                    Array outline = view.GetOutline() as Array;
                    if (outline != null && outline.Length >= 4)
                    {
                        double width = Convert.ToDouble(outline.GetValue(2), CultureInfo.InvariantCulture) - Convert.ToDouble(outline.GetValue(0), CultureInfo.InvariantCulture);
                        double height = Convert.ToDouble(outline.GetValue(3), CultureInfo.InvariantCulture) - Convert.ToDouble(outline.GetValue(1), CultureInfo.InvariantCulture);
                        views.Add(Tuple.Create(view, width * height));
                    }
                }
                view = view.GetNextView() as View;
            }
            CylinderInfo turning = cachedTurningAxis ?? (geometry != null ? FindTurningAxis(geometry) : null);
            if (turning != null)
            {
                int axis = TurningAxisIndex(turning);
                var axialHorizontal = views.Where(item =>
                    GetProjectedAxis(item.Item1.ModelToViewTransform?.ArrayData as double[], 0) == axis)
                    .OrderByDescending(item => item.Item2).FirstOrDefault();
                if (axialHorizontal != null) return axialHorizontal.Item1;
                var axialVertical = views.Where(item =>
                    GetProjectedAxis(item.Item1.ModelToViewTransform?.ArrayData as double[], 1) == axis)
                    .OrderByDescending(item => item.Item2).FirstOrDefault();
                if (axialVertical != null) return axialVertical.Item1;
            }
            return views.Where(v => v.Item1.GetBaseView() == null).OrderByDescending(v => v.Item2).Select(v => v.Item1).FirstOrDefault() ??
                views.OrderByDescending(v => v.Item2).Select(v => v.Item1).FirstOrDefault();
        }
        private static View FindDrawingView(DrawingDoc drawing, string viewName)
        {
            View view = drawing.GetFirstView() as View;
            while (view != null)
            {
                if (string.Equals(view.GetName2(), viewName, StringComparison.Ordinal)) return view;
                view = view.GetNextView() as View;
            }
            return null;
        }

        private static View FindViewOrientation(DrawingDoc drawing, string orientationName)
        {
            View view = drawing.GetFirstView() as View;
            while (view != null)
            {
                if (string.Equals(view.GetOrientationName(), orientationName, StringComparison.OrdinalIgnoreCase))
                    return view;
                view = view.GetNextView() as View;
            }
            return null;
        }

        private static bool AddJisLeaderNote(ModelDoc2 drawingModel, DrawingDoc drawing,
            string text, object modelEntity, double x, double y, List<string> failures,
            string modelPath, View targetView = null, bool targetIsViewEntity = false,
            double[] attachmentPoint = null)
        {
            drawingModel.ClearSelection2(true);
            if (modelEntity == null || attachmentPoint == null || attachmentPoint.Length < 3)
            {
                failures.Add(Path.GetFileName(modelPath) + ": callout has no projected chamfer edge point: " + text + ".");
                return false;
            }

            Note note = drawingModel.InsertNote(text) as Note;
            Annotation annotation = note?.GetAnnotation() as Annotation;
            if (annotation == null)
            {
                failures.Add(Path.GetFileName(modelPath) + ": could not create callout " + text + ".");
                drawingModel.ClearSelection2(true);
                return false;
            }

            annotation.SetPosition(x, y, 0);
            int leaderStatus = annotation.SetLeader3((int)swLeaderStyle_e.swSTRAIGHT,
                (int)swLeaderSide_e.swLS_SMART, true, false, false, false);
            bool leaderAttached = leaderStatus == 0 &&
                annotation.SetLeaderAttachmentPointAtIndex(0, attachmentPoint[0], attachmentPoint[1], attachmentPoint[2]);
            if (!leaderAttached)
            {
                drawingModel.ClearSelection2(true);
                if (annotation.Select3(false, null)) drawingModel.Extension.DeleteSelection2(0);
                failures.Add(Path.GetFileName(modelPath) + ": SolidWorks could not place the leader on the projected chamfer edge for " + text + ".");
                return false;
            }

            drawingModel.ClearSelection2(true);
            return true;
        }

        private static double[] GetTurningDatum(GeometryInfo bounds, View view, CylinderInfo axis)
        {
            if (view == null) return null;
            int index = TurningAxisIndex(axis);
            double[] transform = view.ModelToViewTransform?.ArrayData as double[];
            if (transform == null) return null;
            double[] datum = { axis.OriginX, axis.OriginY, axis.OriginZ };
            double[] minimum = { bounds.MinX, bounds.MinY, bounds.MinZ };
            double[] maximum = { bounds.MaxX, bounds.MaxY, bounds.MaxZ };
            datum[index] = transform[index * 3] >= 0 ? minimum[index] : maximum[index];
            return datum;
        }

        private static void AddExteriorCylinderDimensions(DrawingDoc drawing, ModelDoc2 model, MathUtility mathUtility,
            GeometryInfo geometry, List<string> failures, ViewEdgeCache viewEdgeCache)
        {
            if (geometry?.Cylinders == null || geometry.Cylinders.Count == 0) return;
            var candidates = geometry.Cylinders
                .Where(c => c != null && c.IsExteriorCylinder && c.HasAxialExtent &&
                    !c.VerifiedHoleTopology && c.Diameter > 0.1 &&
                    Math.Abs(c.AxialEndMm - c.AxialStartMm) > 0.1)
                .ToList();
            if (candidates.Count == 0) return;

            var orthoViews = new List<View>();
            for (View v = (drawing.GetFirstView() as View)?.GetNextView() as View;
                v != null; v = v.GetNextView() as View)
            {
                if (IsDimensionView(v)) orthoViews.Add(v);
            }
            if (orthoViews.Count == 0) return;

            // Only dimension genuine full exterior cylinders (pins, bosses, stepped shafts) —
            // never partial corner fillets (90° blends have no 360° circle rim).
            bool IsExteriorCylinderCircle(CachedCircleEdge c, CylinderInfo cyl)
            {
                if (c.Edge == null || Math.Abs(c.RadiusMm - cyl.Radius) > 0.05) return false;
                double dot = Math.Abs(c.AxisX * cyl.DirectionX + c.AxisY * cyl.DirectionY + c.AxisZ * cyl.DirectionZ);
                if (dot < 0.999) return false;
                double dx = c.CenterX - cyl.OriginX, dy = c.CenterY - cyl.OriginY, dz = c.CenterZ - cyl.OriginZ;
                double cx = dy * cyl.DirectionZ - dz * cyl.DirectionY;
                double cy = dz * cyl.DirectionX - dx * cyl.DirectionZ;
                double cz = dx * cyl.DirectionY - dy * cyl.DirectionX;
                if (Math.Sqrt(cx * cx + cy * cy + cz * cz) > 0.10) return false;
                Array adjacent = c.Edge.GetTwoAdjacentFaces2() as Array;
                if (adjacent == null) return false;
                foreach (Face2 face in adjacent.OfType<Face2>())
                {
                    if (face.FaceInSurfaceSense()) continue;
                    Surface s = null;
                    try
                    {
                        s = face.GetSurface() as Surface;
                        if (s != null && s.IsCylinder()) return true;
                    }
                    finally
                    {
                        if (s != null) { try { Marshal.ReleaseComObject(s); } catch { } }
                    }
                }
                return false;
            }

            List<CachedCircleEdge> GetCompleteCircles(View v) =>
                viewEdgeCache != null ? viewEdgeCache.Get(v).CompleteCircles : ViewEdgeSnapshot.Build(v, null).CompleteCircles;

            // Filter to exterior cylinders verified by at least one complete circular rim in any view.
            var verified = new List<CylinderInfo>();
            foreach (CylinderInfo cyl in candidates)
            {
                bool hasCompleteRim = false;
                foreach (View v in orthoViews)
                {
                    if (GetCompleteCircles(v).Any(c => IsExteriorCylinderCircle(c, cyl)))
                    {
                        hasCompleteRim = true;
                        break;
                    }
                }
                if (hasCompleteRim) verified.Add(cyl);
            }
            if (verified.Count == 0) return;

            // Deduplicate coaxial identical-diameter segments (e.g. split faces), then group by diameter.
            var uniqueCylinders = new List<CylinderInfo>();
            foreach (CylinderInfo cyl in verified)
            {
                bool duplicate = uniqueCylinders.Any(existing =>
                    Math.Abs(existing.Diameter - cyl.Diameter) <= 0.05 && SameCylinderAxisLine(existing, cyl));
                if (!duplicate) uniqueCylinders.Add(cyl);
            }

            // Order strictly smallest diameter FIRST (inner, closer to part) -> largest LAST (outer)
            // so witness lines never cross and dimension labels never collide.
            var groups = uniqueCylinders
                .GroupBy(c => Math.Round(c.Diameter, 2))
                .OrderBy(g => g.Key)
                .ToList();

            SelectionMgr selection = model.SelectionManager as SelectionMgr;
            SelectData selectData = selection?.CreateSelectData();
            if (selectData == null) return;

            // Measure existing annotation extents per view once so diameter lanes clear ordinate chains.
            var viewAnnotBounds = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (View v in orthoViews)
            {
                double[] o = v.GetOutline() as double[];
                if (o == null || o.Length < 4) continue;
                double minX = o[0], minY = o[1], maxX = o[2], maxY = o[3];
                foreach (DisplayDimension dim in ViewDimensions(v))
                {
                    double[] pos = (dim.GetAnnotation() as Annotation)?.GetPosition() as double[];
                    if (pos == null || pos.Length < 2) continue;
                    if (pos[0] < minX) minX = pos[0];
                    if (pos[0] > maxX) maxX = pos[0];
                    if (pos[1] < minY) minY = pos[1];
                    if (pos[1] > maxY) maxY = pos[1];
                }
                viewAnnotBounds[v.GetName2()] = new[] { minX, minY, maxX, maxY };
            }

            var laneBySide = new Dictionary<string, int>(StringComparer.Ordinal);
            int NextLane(string sideKey)
            {
                laneBySide.TryGetValue(sideKey, out int lane);
                laneBySide[sideKey] = lane + 1;
                return lane;
            }

            void FormatExteriorDiameter(DisplayDimension display, double diameter, int count)
            {
                string prefix = count > 1 ? count.ToString(CultureInfo.InvariantCulture) + " - <MOD-DIAM>" : "<MOD-DIAM>";
                display.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, prefix);
                int precision = 0;
                while (precision < 3 && Math.Abs(diameter - Math.Round(diameter, precision)) > 0.0005)
                    precision++;
                try { display.SetPrecision2(precision, -1, -1, -1); } catch { }
            }

            const double laneStep = 0.009;
            foreach (var group in groups)
            {
                List<CylinderInfo> cyls = group.ToList();
                CylinderInfo rep = cyls[0];
                double diameter = rep.Diameter;
                int count = cyls.Count;
                int cylAxis = TurningAxisIndex(rep);
                bool placed = false;

                // 1. Prefer a PROFILE view (cylinder axis lies in the view plane) — standard JIS for stepped pins/shafts.
                foreach (View v in orthoViews)
                {
                    if (placed) break;
                    MathTransform xform = v.ModelToViewTransform;
                    double[] t = xform?.ArrayData as double[];
                    if (t == null || t.Length < 9) continue;
                    int hAxis = GetProjectedAxis(t, 0);
                    int vAxis = GetProjectedAxis(t, 1);
                    bool axisHorizontal = hAxis == cylAxis;
                    bool axisVertical = vAxis == cylAxis;
                    if (!axisHorizontal && !axisVertical) continue;

                    double[] outline = v.GetOutline() as double[];
                    if (outline == null || outline.Length < 4 || !drawing.ActivateView(v.GetName2())) continue;
                    selectData.View = v;

                    double midpoint = (rep.AxialStartMm + rep.AxialEndMm) / 2.0;
                    double[] midModel =
                    {
                        (rep.OriginX + midpoint * rep.DirectionX) / 1000.0,
                        (rep.OriginY + midpoint * rep.DirectionY) / 1000.0,
                        (rep.OriginZ + midpoint * rep.DirectionZ) / 1000.0
                    };
                    double[] projected = ToSheetCoordinatesFast(t, midModel, mathUtility, xform);
                    if (projected == null) continue;

                    double[] annotBox = viewAnnotBounds.TryGetValue(v.GetName2(), out double[] ab) ? ab : outline;
                    string sideKey;
                    double textX, textY;
                    int lane;
                    if (axisHorizontal)
                    {
                        bool closerToLeft = (projected[0] - outline[0]) < (outline[2] - projected[0]);
                        sideKey = v.GetName2() + (closerToLeft ? ":L" : ":R");
                        lane = NextLane(sideKey);
                        if (closerToLeft)
                        {
                            double baseLeft = Math.Min(outline[0] - 0.010, annotBox[0] - 0.008);
                            textX = baseLeft - lane * laneStep;
                        }
                        else
                        {
                            double baseRight = Math.Max(outline[2] + 0.010, annotBox[2] + 0.010);
                            textX = baseRight + lane * laneStep;
                        }
                        textY = projected[1];
                    }
                    else
                    {
                        bool closerToTop = (outline[3] - projected[1]) < (projected[1] - outline[1]);
                        sideKey = v.GetName2() + (closerToTop ? ":T" : ":B");
                        lane = NextLane(sideKey);
                        textX = projected[0];
                        if (closerToTop)
                        {
                            double baseTop = Math.Max(outline[3] + 0.010, annotBox[3] + 0.008);
                            textY = baseTop + lane * laneStep;
                        }
                        else
                        {
                            double baseBottom = Math.Min(outline[1] - 0.010, annotBox[1] - 0.010);
                            textY = baseBottom - lane * laneStep;
                        }
                    }

                    // 1A. Try edge-on complete circle (fast, uses cached edges, 0 extra COM scans).
                    foreach (CachedCircleEdge c in GetCompleteCircles(v))
                    {
                        if (!IsExteriorCylinderCircle(c, rep)) continue;
                        model.ClearSelection2(true);
                        Entity ent = (Entity)(object)c.Edge;
                        if (!(v.SelectEntity(ent, false) || ent.Select4(false, selectData))) continue;
                        DisplayDimension display = model.AddDimension2(textX, textY, 0) as DisplayDimension;
                        if (display == null) continue;
                        Dimension dimVal = display.GetDimension2(0);
                        if (dimVal == null || Math.Abs(Math.Abs(dimVal.SystemValue) * 1000.0 - diameter) > 0.05)
                        {
                            model.ClearSelection2(true);
                            if ((display.GetAnnotation() as Annotation)?.Select3(false, null) == true)
                                model.Extension.DeleteSelection2(0);
                            continue;
                        }
                        FormatExteriorDiameter(display, diameter, count);
                        placed = true;
                        break;
                    }
                    if (placed) break;

                    // 1B. Try picking the two opposite silhouette/profile edges across the cylinder midpoint.
                    double radiusSheet = (diameter * Math.Abs(v.ScaleDecimal)) / 2000.0;
                    model.ClearSelection2(true);
                    bool SelectAt(double sx, double sy, bool append) =>
                        model.Extension.SelectByID2("", "EDGE", sx, sy, 0, append, 0, null, 0) ||
                        model.Extension.SelectByID2("", "SILHOUETTEEDGE", sx, sy, 0, append, 0, null, 0);
                    bool twoSelected = axisHorizontal
                        ? SelectAt(projected[0], projected[1] + radiusSheet, false) &&
                          SelectAt(projected[0], projected[1] - radiusSheet, true)
                        : SelectAt(projected[0] + radiusSheet, projected[1], false) &&
                          SelectAt(projected[0] - radiusSheet, projected[1], true);
                    if (twoSelected && selection.GetSelectedObjectCount2(-1) == 2)
                    {
                        DisplayDimension display = (axisHorizontal
                            ? model.AddVerticalDimension2(textX, textY, 0)
                            : model.AddHorizontalDimension2(textX, textY, 0)) as DisplayDimension;
                        if (display != null)
                        {
                            Dimension dimVal = display.GetDimension2(0);
                            if (dimVal != null && Math.Abs(Math.Abs(dimVal.SystemValue) * 1000.0 - diameter) <= 0.05)
                            {
                                FormatExteriorDiameter(display, diameter, count);
                                placed = true;
                            }
                            else
                            {
                                model.ClearSelection2(true);
                                if ((display.GetAnnotation() as Annotation)?.Select3(false, null) == true)
                                    model.Extension.DeleteSelection2(0);
                            }
                        }
                    }
                    if (!placed) laneBySide[sideKey] = lane; // reclaim unused lane
                }

                // 2. Fallback: Face-on view circular rim (e.g. boss facing directly toward Main).
                if (!placed)
                {
                    foreach (View v in orthoViews)
                    {
                        if (placed) break;
                        double[] t = v.ModelToViewTransform?.ArrayData as double[];
                        if (t == null || t.Length < 9 || GetProjectedAxis(t, 2) != cylAxis) continue;
                        double[] outline = v.GetOutline() as double[];
                        if (outline == null || outline.Length < 4 || !drawing.ActivateView(v.GetName2())) continue;
                        selectData.View = v;
                        string sideKey = v.GetName2() + ":TL";
                        foreach (CachedCircleEdge c in GetCompleteCircles(v))
                        {
                            if (!IsExteriorCylinderCircle(c, rep)) continue;
                            model.ClearSelection2(true);
                            Entity ent = (Entity)(object)c.Edge;
                            if (!(v.SelectEntity(ent, false) || ent.Select4(false, selectData))) continue;
                            int lane = NextLane(sideKey);
                            DisplayDimension display = model.AddDimension2(
                                outline[0] - 0.010 - lane * 0.008, outline[3] + 0.008 + lane * 0.007, 0) as DisplayDimension;
                            if (display == null)
                            {
                                laneBySide[sideKey] = lane;
                                continue;
                            }
                            FormatExteriorDiameter(display, diameter, count);
                            placed = true;
                            break;
                        }
                    }
                }
            }
            model.ClearSelection2(true);
        }

        private static void AddTurningDiameters(DrawingDoc drawing, ModelDoc2 model, View mainView, MathUtility mathUtility,
            GeometryInfo geometry, CylinderInfo axis, List<string> failures)
        {
            // Order smallest diameter FIRST (inner, closest to part) -> largest LAST (outer).
            var diameters = geometry.Cylinders.Where(c => c.IsExteriorCylinder && SameCylinderAxisLine(axis, c))
                .Select(c => Math.Round(c.Diameter, 3)).Distinct().OrderBy(d => d).ToList();
            AddTurningProfileDiameters(drawing, model, mainView, mathUtility, axis, diameters, geometry.Cylinders);
            if (mainView != null && diameters.Count > 0 && drawing.ActivateView(mainView.GetName2()))
            {
                var outline = mainView.GetOutline() as double[];
                var edges = GetVisiblePartEntities(mainView, swViewEntityType_e.swViewEntityType_Edge);
                var selection = model.SelectionManager as SelectionMgr;
                var data = selection?.CreateSelectData();
                if (outline != null && edges != null && data != null)
                {
                    data.View = mainView;
                    int existingCount = ViewDimensions(mainView).Count(d =>
                        d.Type2 == (int)swDimensionType_e.swLinearDimension &&
                        (d.GetText((int)swDimensionTextParts_e.swDimensionTextPrefix) ?? "").Contains("MOD-DIAM"));
                    int mainLane = existingCount;
                    foreach (double targetDiameter in diameters.OrderBy(d => d).ToArray())
                    {
                        foreach (Edge edge in edges.OfType<Edge>())
                        {
                            var curve = edge.GetCurve() as Curve;
                            var circle = curve?.IsCircle() == true ? curve.CircleParams as double[] : null;
                            if (circle == null || circle.Length < 7 ||
                                Math.Abs(circle[3 + TurningAxisIndex(axis)]) < 0.999) continue;
                            double diameter = Math.Round(circle[6] * 2000, 3);
                            if (Math.Abs(diameter - targetDiameter) > 0.001) continue;
                            var adjacent = edge.GetTwoAdjacentFaces2() as Array;
                            if (adjacent == null || !adjacent.OfType<Face2>().Any(face => !face.FaceInSurfaceSense() &&
                                (face.GetSurface() as Surface)?.IsCylinder() == true)) continue;
                            model.ClearSelection2(true);
                            if (!(edge is Entity entity) ||
                                !(mainView.SelectEntity(entity, false) || entity.Select4(false, data))) continue;
                            var display = model.AddDimension2(outline[0] - 0.010 - mainLane * 0.009, (outline[1] + outline[3]) / 2, 0) as DisplayDimension;
                            if (display == null) continue;
                            var value = display.GetDimension2(0);
                            if (value == null || Math.Abs(Math.Abs(value.SystemValue) * 1000 - diameter) > 0.001)
                            {
                                model.ClearSelection2(true);
                                if ((display.GetAnnotation() as Annotation)?.Select3(false, null) == true)
                                    model.Extension.DeleteSelection2(0);
                                continue;
                            }
                            display.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, "<MOD-DIAM>");
                            diameters.Remove(targetDiameter);
                            mainLane++;
                            break;
                        }
                    }
                }
                model.ClearSelection2(true);
            }
            for (View profileView = (drawing.GetFirstView() as View)?.GetNextView() as View;
                profileView != null && diameters.Count > 0; profileView = profileView.GetNextView() as View)
            {
                if (profileView.GetName2() == mainView?.GetName2() ||
                    GetProjectedAxis(profileView.ModelToViewTransform?.ArrayData as double[], 0) != TurningAxisIndex(axis)) continue;
                AddTurningProfileDiameters(drawing, model, profileView, mathUtility, axis, diameters, geometry.Cylinders);
            }
            for (View view = (drawing.GetFirstView() as View)?.GetNextView() as View;
                view != null && diameters.Count > 0; view = view.GetNextView() as View)
            {
                if (GetProjectedAxis(view.ModelToViewTransform?.ArrayData as double[], 2) != TurningAxisIndex(axis)) continue;

                var outline = view.GetOutline() as double[];
                if (outline == null || !drawing.ActivateView(view.GetName2())) continue;
                int count = 0;
                void DimensionRims()
                {
                    var edges = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_Edge);
                    foreach (Edge edge in (edges ?? new object[0]).OfType<Edge>())
                    {
                        Curve curve = edge.GetCurve() as Curve;
                        if (curve == null || !curve.IsCircle()) continue;
                        double[] circle = curve.CircleParams as double[];
                        if (circle == null) continue;
                        double diameter = Math.Round(circle[6] * 2000, 3);
                        if (!diameters.Contains(diameter)) continue;
                        var adjacent = edge.GetTwoAdjacentFaces2() as Array;
                        if (adjacent == null || !adjacent.OfType<Face2>().Any(face =>
                            !face.FaceInSurfaceSense() && (face.GetSurface() as Surface)?.IsCylinder() == true)) continue;
                        model.ClearSelection2(true);
                        if (edge is Entity entity && view.SelectEntity(entity, false) &&
                            model.AddDiameterDimension2(outline[2] + 0.006, outline[3] + 0.006 + count * 0.005, 0) != null)
                        {
                            diameters.Remove(diameter);
                            count++;
                        }
                    }
                }

                DimensionRims();
                if (diameters.Count > 0 && view.SetDisplayMode3(false,
                    (int)swDisplayMode_e.swHIDDEN_GREYED, false, false))
                    DimensionRims();
            }
            model.ClearSelection2(true);
            foreach (double diameter in diameters)
                failures.Add("No visible end-view rim for exterior diameter Ø" + diameter.ToString(CultureInfo.InvariantCulture) + ".");
        }

        private static void AddTurningProfileDiameters(DrawingDoc drawing, ModelDoc2 model,
            View view, MathUtility mathUtility, CylinderInfo axis, List<double> remaining, List<CylinderInfo> cylinders)
        {
            if (view == null || mathUtility == null || !drawing.ActivateView(view.GetName2())) return;
            var silhouettes = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_SilhouetteEdge);
            var outline = view.GetOutline() as double[];
            if (outline == null) return;
            var transform = view.ModelToViewTransform;
            double[] center = ToSheetCoordinates(mathUtility, transform,
                new[] { axis.OriginX / 1000, axis.OriginY / 1000, axis.OriginZ / 1000 });
            if (center == null) return;

            var profile = new List<Tuple<object, double, double, double, double>>();
            foreach (SilhouetteEdge edge in (silhouettes ?? new object[0]).OfType<SilhouetteEdge>())
            {
                try
                {
                    var startModel = edge.GetStartPoint()?.ArrayData as double[];
                    var endModel = edge.GetEndPoint()?.ArrayData as double[];
                    double[] start = ToSheetCoordinates(mathUtility, transform, startModel);
                    double[] end = ToSheetCoordinates(mathUtility, transform, endModel);
                    if (start == null || end == null || Math.Abs(start[1] - end[1]) > 0.00002) continue;
                    Face2 face = edge.GetFace();
                    Surface surface = face?.GetSurface() as Surface;
                    if (face != null && (surface?.IsCylinder() != true || face.FaceInSurfaceSense())) continue;
                    int axialIndex = TurningAxisIndex(axis);
                    foreach (CylinderInfo candidate in cylinders)
                    {
                        if (!candidate.IsExteriorCylinder || !candidate.HasAxialExtent ||
                            !SameCylinderAxisLine(axis, candidate)) continue;
                        double radiusOnSheet = candidate.Diameter * view.ScaleDecimal / 2000;
                        double ordinate = (start[1] + end[1]) / 2;
                        if (Math.Abs(Math.Abs(ordinate - center[1]) - radiusOnSheet) > 0.00005) continue;
                        double offset = new[] { candidate.OriginX, candidate.OriginY, candidate.OriginZ }[axialIndex];
                        double sign = new[] { candidate.DirectionX, candidate.DirectionY, candidate.DirectionZ }[axialIndex];
                        double first = offset + candidate.AxialStartMm * sign;
                        double last = offset + candidate.AxialEndMm * sign;
                        double low = Math.Min(startModel[axialIndex], endModel[axialIndex]) * 1000;
                        double high = Math.Max(startModel[axialIndex], endModel[axialIndex]) * 1000;
                        if (low < Math.Min(first, last) - 0.05 || high > Math.Max(first, last) + 0.05) continue;
                        profile.Add(Tuple.Create((object)edge, Math.Round(candidate.Diameter, 3),
                            Math.Min(start[0], end[0]), Math.Max(start[0], end[0]), ordinate));
                    }
                }
                catch (System.Runtime.InteropServices.COMException ex) when (ex.ErrorCode == unchecked((int)0x80010105))
                {
                    // Some drawing silhouettes do not expose usable geometry.
                    // Continue with other silhouettes and real model edges.
                }
            }
            SelectionMgr selection = model.SelectionManager as SelectionMgr;
            SelectData data = selection?.CreateSelectData();
            if (data == null) return;
            data.View = view;
            // Imported split cylinders can expose their profile as real B-rep
            // edges instead of generated silhouettes.
            var visible = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_Edge);
            foreach (Edge edge in (visible ?? new object[0]).OfType<Edge>())
            {
                if ((edge.GetCurve() as Curve)?.IsLine() != true) continue;
                var adjacent = edge.GetTwoAdjacentFaces2() as Array;
                if (adjacent == null) continue;
                var start = ToSheetCoordinates(mathUtility, transform, (edge.GetStartVertex() as Vertex)?.GetPoint() as double[]);
                var end = ToSheetCoordinates(mathUtility, transform, (edge.GetEndVertex() as Vertex)?.GetPoint() as double[]);
                if (start == null || end == null || Math.Abs(start[1] - end[1]) > 0.00002) continue;
                foreach (Face2 face in adjacent.OfType<Face2>())
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface?.IsCylinder() != true || face.FaceInSurfaceSense()) continue;
                    var cylinder = surface.CylinderParams as double[];
                    if (cylinder == null || cylinder.Length < 7 ||
                        Math.Abs(cylinder[3 + TurningAxisIndex(axis)]) < 0.999) continue;
                    profile.Add(Tuple.Create((object)edge, Math.Round(cylinder[6] * 2000, 3),
                        Math.Min(start[0], end[0]), Math.Max(start[0], end[0]), (start[1] + end[1]) / 2));
                }
            }
            bool SelectProfile(object edge, bool append)
            {
                return edge is SilhouetteEdge silhouette ? silhouette.Select2(append, data) :
                    edge is Entity entity && (view.SelectEntity(entity, append) || entity.Select4(append, data));
            }
            // Unified ascending diameter pass: smallest diameter ALWAYS inner (lane 0),
            // largest diameter ALWAYS outer (highest lane) with 9 mm spacing.
            int lane = 0;
            const double turningLaneStep = 0.009;
            foreach (double diameter in remaining.OrderBy(d => d).ToArray())
            {
                bool placed = false;
                double radius = diameter * view.ScaleDecimal / 2000;
                double textX = outline[0] - 0.010 - lane * turningLaneStep;
                var upper = profile.Where(e => e.Item2 == diameter && Math.Abs(e.Item5 - center[1] - radius) < 0.00005);
                var lower = profile.Where(e => e.Item2 == diameter && Math.Abs(e.Item5 - center[1] + radius) < 0.00005);
                foreach (var pair in from top in upper from bottom in lower
                                     where Math.Min(top.Item4, bottom.Item4) - Math.Max(top.Item3, bottom.Item3) > 0.00002
                                     select Tuple.Create(top, bottom))
                {
                    model.ClearSelection2(true);
                    DisplayDimension dimension;
                    try
                    {
                        if (!SelectProfile(pair.Item1.Item1, false) || !SelectProfile(pair.Item2.Item1, true)) continue;
                        dimension = model.AddDimension2(textX, center[1], 0) as DisplayDimension;
                    }
                    catch (System.Runtime.InteropServices.COMException ex) when (ex.ErrorCode == unchecked((int)0x80010105))
                    {
                        continue;
                    }
                    if (dimension == null) continue;
                    dimension.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, "<MOD-DIAM>");
                    remaining.Remove(diameter);
                    lane++;
                    placed = true;
                    break;
                }
                if (placed) continue;

                // Pick the two projected sides at the middle of the verified
                // cylindrical station when SolidWorks omits a selectable silhouette.
                foreach (CylinderInfo cylinder in cylinders.Where(c => c.IsExteriorCylinder &&
                    c.HasAxialExtent && SameCylinderAxisLine(axis, c) && Math.Abs(c.Diameter - diameter) < 0.001))
                {
                    double midpoint = (cylinder.AxialStartMm + cylinder.AxialEndMm) / 2;
                    double[] point =
                    {
                        (cylinder.OriginX + midpoint * cylinder.DirectionX) / 1000,
                        (cylinder.OriginY + midpoint * cylinder.DirectionY) / 1000,
                        (cylinder.OriginZ + midpoint * cylinder.DirectionZ) / 1000
                    };
                    double[] projected = ToSheetCoordinates(mathUtility, transform, point);
                    if (projected == null) continue;
                    model.ClearSelection2(true);
                    bool SelectSide(double y, bool append) =>
                        model.Extension.SelectByID2("", "EDGE", projected[0], y, 0, append, 0, null, 0) ||
                        model.Extension.SelectByID2("", "SILHOUETTEEDGE", projected[0], y, 0, append, 0, null, 0);
                    if (!SelectSide(projected[1] + radius, false) || !SelectSide(projected[1] - radius, true) ||
                        selection.GetSelectedObjectCount2(-1) != 2) continue;
                    var display = model.AddVerticalDimension2(textX, projected[1], 0) as DisplayDimension;
                    if (display == null) continue;
                    if (Math.Abs(Math.Abs(display.GetDimension2(0).SystemValue) * 1000 - diameter) > 0.001)
                    {
                        model.ClearSelection2(true);
                        if ((display.GetAnnotation() as Annotation)?.Select3(false, null) == true)
                            model.Extension.DeleteSelection2(0);
                        continue;
                    }
                    display.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, "<MOD-DIAM>");
                    remaining.Remove(diameter);
                    lane++;
                    break;
                }
            }
            model.ClearSelection2(true);
        }

        private static bool TryTurningSilhouetteDimension(DrawingDoc drawing, ModelDoc2 model,
            View view, bool chamfer, double x, double y)
        {
            var silhouettes = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_SilhouetteEdge);
            if (silhouettes == null || !drawing.ActivateView(view.GetName2())) return false;
            var selection = model.SelectionManager as SelectionMgr;
            var data = selection?.CreateSelectData();
            if (data == null) return false;
            data.View = view;
            var edges = silhouettes.OfType<SilhouetteEdge>().Where(e => e.GetFace() != null).ToList();
            foreach (var edge in edges)
            {
                Face2 face = edge.GetFace();
                Surface surface = face.GetSurface() as Surface;
                if ((!chamfer && face.FaceInSurfaceSense()) || surface == null ||
                    (chamfer ? !surface.IsCone() : !surface.IsTorus())) continue;
                model.ClearSelection2(true);
                if (!edge.Select2(false, data)) continue;
                if (!chamfer)
                {
                    var radius = model.AddDimension2(x, y, 0) as DisplayDimension;
                    if (radius != null && radius.Type2 == (int)swDimensionType_e.swRadialDimension) return true;
                    if (radius != null)
                    {
                        model.ClearSelection2(true);
                        (radius.GetAnnotation() as Annotation)?.Select3(false, null);
                        model.Extension.DeleteSelection2(0);
                    }
                    continue;
                }
                double[] first = edge.GetStartPoint()?.ArrayData as double[];
                double[] last = edge.GetEndPoint()?.ArrayData as double[];
                if (first == null || last == null) continue;
                foreach (var lead in edges)
                {
                    if ((lead.GetFace()?.GetSurface() as Surface)?.IsCylinder() != true) continue;
                    bool Touches(double[] a, double[] b) => a != null && b != null &&
                        a.Zip(b, (m, n) => (m - n) * (m - n)).Sum() < 1e-10;
                    double[] start = lead.GetStartPoint()?.ArrayData as double[];
                    double[] end = lead.GetEndPoint()?.ArrayData as double[];
                    if (!Touches(first, start) && !Touches(first, end) && !Touches(last, start) && !Touches(last, end)) continue;
                    model.ClearSelection2(true);
                    if (edge.Select2(false, data) && lead.Select2(true, data) &&
                        drawing.AddChamferDim(x, y, 0) != null) return true;
                }
            }
            model.ClearSelection2(true);
            return false;
        }
        private static void ApplyChamferQuantityPrefix(DisplayDimension display, int count)
        {
            if (display == null || count <= 1) return;
            string qtyPrefix = count.ToString(CultureInfo.InvariantCulture) + " - ";
            string existing = display.GetText((int)swDimensionTextParts_e.swDimensionTextPrefix) ?? string.Empty;
            if (!existing.StartsWith(qtyPrefix, StringComparison.Ordinal))
                display.SetText((int)swDimensionTextParts_e.swDimensionTextPrefix, qtyPrefix + existing);
        }

        private static Dictionary<double, int> CountPlanarChamfersByBevelLength(ModelDoc2 source, TransitionCache transitions)
        {
            var counts = new Dictionary<double, int>();
            PartDoc part = source as PartDoc;
            Array bodies = part?.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null) return counts;
            foreach (Body2 body in bodies.OfType<Body2>())
            {
                Array faces = body.GetFaces() as Array;
                if (faces == null) continue;
                foreach (Face2 face in faces.OfType<Face2>())
                {
                    if (transitions.IsTextFace(face) || transitions.FaceKind(face) != 1) continue;
                    Array faceEdges = face.GetEdges() as Array;
                    if (faceEdges == null) continue;
                    double bestDiagMm = double.MaxValue;
                    foreach (Edge e in faceEdges.OfType<Edge>())
                    {
                        Curve curve = null;
                        try
                        {
                            curve = e.GetCurve() as Curve;
                            if (curve == null || !curve.IsLine()) continue;
                            double[] a = ReadModelPoint((e.GetStartVertex() as Vertex)?.GetPoint() as Array);
                            double[] b = ReadModelPoint((e.GetEndVertex() as Vertex)?.GetPoint() as Array);
                            if (a == null || b == null) continue;
                            double dx = b[0] - a[0], dy = b[1] - a[1], dz = b[2] - a[2];
                            double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                            if (len <= 1e-6) continue;
                            double ux = Math.Abs(dx / len), uy = Math.Abs(dy / len), uz = Math.Abs(dz / len);
                            // Bevel diagonal edge is NOT aligned with any principal axis (X/Y/Z).
                            if (ux >= 0.999 || uy >= 0.999 || uz >= 0.999) continue;
                            double lenMm = len * 1000.0;
                            if (lenMm < bestDiagMm) bestDiagMm = lenMm;
                        }
                        finally
                        {
                            if (curve != null) { try { Marshal.ReleaseComObject(curve); } catch { } }
                        }
                    }
                    if (bestDiagMm < double.MaxValue)
                    {
                        double key = Math.Round(bestDiagMm, 2);
                        counts.TryGetValue(key, out int cur);
                        counts[key] = cur + 1;
                    }
                }
            }
            return counts;
        }

        private static bool TryAddNativeConicalChamferDimension(DrawingDoc drawing, ModelDoc2 model,
            View view, ChamferInfo chamfer, int count, double textX, double textY,
            MathUtility mathUtility, ViewEdgeCache viewEdgeCache)
        {
            if (view == null || chamfer?.TargetEdges == null || !drawing.ActivateView(view.GetName2()))
                return false;
            model.SetPickMode();
            var selection = model.SelectionManager as SelectionMgr;
            var data = selection?.CreateSelectData();
            if (data == null) return false;
            data.View = view;

            var targetEdges = chamfer.TargetEdges.OfType<Edge>().ToList();
            if (targetEdges.Count == 0) return false;

            // Identify the exact conical chamfer face(s) & geometry params (RCW-independent matching).
            var coneFaces = new List<Face2>();
            var coneParamsList = new List<double[]>();
            foreach (Edge te in targetEdges)
            {
                Array adj = te.GetTwoAdjacentFaces2() as Array;
                if (adj == null) continue;
                foreach (Face2 f in adj.OfType<Face2>())
                {
                    Surface s = null;
                    try
                    {
                        s = f.GetSurface() as Surface;
                        if (s != null && s.IsCone())
                        {
                            coneFaces.Add(f);
                            double[] cp = s.ConeParams as double[];
                            if (cp != null && cp.Length >= 8) coneParamsList.Add(cp);
                        }
                    }
                    finally
                    {
                        if (s != null) { try { Marshal.ReleaseComObject(s); } catch { } }
                    }
                }
            }
            if (coneFaces.Count == 0) return false;

            bool MatchesChamferCone(Face2 face)
            {
                if (face == null) return false;
                if (coneFaces.Any(cf => object.Equals(cf, face))) return true;
                Surface s = null;
                try
                {
                    s = face.GetSurface() as Surface;
                    if (s == null || !s.IsCone()) return false;
                    double[] cp = s.ConeParams as double[];
                    if (cp == null || cp.Length < 8) return false;
                    foreach (double[] targetCp in coneParamsList)
                    {
                        double dx = cp[0] - targetCp[0], dy = cp[1] - targetCp[1], dz = cp[2] - targetCp[2];
                        double dot = Math.Abs(cp[3] * targetCp[3] + cp[4] * targetCp[4] + cp[5] * targetCp[5]);
                        if (dx * dx + dy * dy + dz * dz < 1e-6 && dot > 0.999 && Math.Abs(cp[7] - targetCp[7]) < 0.02)
                            return true;
                    }
                }
                finally
                {
                    if (s != null) { try { Marshal.ReleaseComObject(s); } catch { } }
                }
                return false;
            }

            double[] SafeStart(SilhouetteEdge se)
            {
                try { return se.GetStartPoint()?.ArrayData as double[]; }
                catch { return null; }
            }
            double[] SafeEnd(SilhouetteEdge se)
            {
                try { return se.GetEndPoint()?.ArrayData as double[]; }
                catch { return null; }
            }

            bool Touches(double[] a, double[] b)
            {
                if (a == null || b == null || a.Length < 3 || b.Length < 3) return false;
                double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
                return dx * dx + dy * dy + dz * dz < 2.25e-8; // 0.15 mm tolerance
            }

            bool TryPairChamferDim(string tag, Func<bool> selectFirst, Func<bool> selectSecond)
            {
                model.ClearSelection2(true);
                if (!selectFirst() || !selectSecond()) return false;
                if (selection.GetSelectedObjectCount2(-1) < 2) return false;
                DisplayDimension created = drawing.AddChamferDim(textX, textY, 0) as DisplayDimension;
                if (created == null) return false;
                ApplyChamferQuantityPrefix(created, count);
                Logger.Info("[CHAMFER] Native conical AddChamferDim succeeded via " + tag + " on " + view.GetName2());
                return true;
            }

            var silhouettes = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_SilhouetteEdge)
                ?.OfType<SilhouetteEdge>().Where(e => { try { return e.GetFace() != null; } catch { return false; } }).ToList()
                ?? new List<SilhouetteEdge>();
            var coneSilhouettes = silhouettes.Where(se => { try { return MatchesChamferCone(se.GetFace()); } catch { return false; } }).ToList();

            // Attempt 1 (fast path when SolidWorks exposes real silhouette edges): Cone silhouette + touching cylinder/plane silhouette.
            foreach (SilhouetteEdge coneSil in coneSilhouettes)
            {
                double[] cStart = SafeStart(coneSil);
                double[] cEnd = SafeEnd(coneSil);
                if (cStart == null || cEnd == null) continue;
                foreach (SilhouetteEdge refSil in silhouettes)
                {
                    if (ReferenceEquals(refSil, coneSil)) continue;
                    Surface rs = null;
                    bool isRefSurface = false;
                    try
                    {
                        rs = refSil.GetFace()?.GetSurface() as Surface;
                        isRefSurface = rs != null && (rs.IsCylinder() || rs.IsPlane());
                    }
                    finally { if (rs != null) { try { Marshal.ReleaseComObject(rs); } catch { } } }
                    if (!isRefSurface) continue;
                    double[] rStart = SafeStart(refSil);
                    double[] rEnd = SafeEnd(refSil);
                    if (!Touches(cStart, rStart) && !Touches(cStart, rEnd) &&
                        !Touches(cEnd, rStart) && !Touches(cEnd, rEnd)) continue;
                    foreach (var marks in new[] { new[] { 0, 0 }, new[] { 1, 2 } })
                    {
                        SelectData d1 = selection.CreateSelectData(); d1.View = view; d1.Mark = marks[0];
                        SelectData d2 = selection.CreateSelectData(); d2.View = view; d2.Mark = marks[1];
                        if (TryPairChamferDim("Sil+Sil", () => coneSil.Select2(false, d1), () => refSil.Select2(true, d2)))
                            return true;
                    }
                }
            }

            // Attempt 2: View-sketch overlay lines + native AddChamferDim (fast & universal for STEP conical chamfers).
            // Also tries direct pure-SILHOUETTEEDGE SelectByID2 (never empty-string "" which picks faces/views).
            MathTransform xform = view.ModelToViewTransform;
            double[] tData = xform?.ArrayData as double[];
            Sketch viewSketch = view.GetSketch() as Sketch;
            MathTransform sheetToSketch = viewSketch?.ModelToSketchTransform;
            double measuredSketchChamferMm = -1;
            string diagInfo = "";
            if (tData != null && tData.Length >= 9 && sheetToSketch != null && mathUtility != null)
            {
                double[] cMin = null, cMax = null;
                double rMin = double.MaxValue, rMax = 0.0;
                foreach (Face2 cf in coneFaces)
                {
                    Array cfEdges = cf.GetEdges() as Array;
                    if (cfEdges == null) continue;
                    foreach (Edge e in cfEdges.OfType<Edge>())
                    {
                        Curve curve = null;
                        try
                        {
                            curve = e.GetCurve() as Curve;
                            double[] cp = curve != null && curve.IsCircle() ? curve.CircleParams as double[] : null;
                            if (cp == null || cp.Length < 7) continue;
                            double r = Math.Abs(cp[6]); // meters
                            if (r < rMin) { rMin = r; cMin = new[] { cp[0], cp[1], cp[2] }; }
                            if (r > rMax) { rMax = r; cMax = new[] { cp[0], cp[1], cp[2] }; }
                        }
                        finally { if (curve != null) { try { Marshal.ReleaseComObject(curve); } catch { } } }
                    }
                }

                if (cMin != null && cMax != null && rMax > rMin + 1e-6)
                {
                    double ax = cMax[0] - cMin[0], ay = cMax[1] - cMin[1], az = cMax[2] - cMin[2];
                    double aLen = Math.Sqrt(ax * ax + ay * ay + az * az);
                    if (aLen > 1e-7)
                    {
                        ax /= aLen; ay /= aLen; az /= aLen;
                        // Radial unit vector lying in the view plane (sheet-UP if horizontal cone, else sheet-RIGHT).
                        double rawX = tData[1], rawY = tData[4], rawZ = tData[7];
                        double dotA = rawX * ax + rawY * ay + rawZ * az;
                        double ux = rawX - dotA * ax, uy = rawY - dotA * ay, uz = rawZ - dotA * az;
                        double uLen = Math.Sqrt(ux * ux + uy * uy + uz * uz);
                        if (uLen < 0.5)
                        {
                            rawX = tData[0]; rawY = tData[3]; rawZ = tData[6];
                            dotA = rawX * ax + rawY * ay + rawZ * az;
                            ux = rawX - dotA * ax; uy = rawY - dotA * ay; uz = rawZ - dotA * az;
                            uLen = Math.Sqrt(ux * ux + uy * uy + uz * uz);
                        }
                        if (uLen > 0.5)
                        {
                            ux /= uLen; uy /= uLen; uz /= uLen;
                            // Top silhouette profile: P1 = inner chamfer end, P2 = outer chamfer end, P3 = along cylinder.
                            double[] p1 = { cMin[0] + rMin * ux, cMin[1] + rMin * uy, cMin[2] + rMin * uz };
                            double[] p2 = { cMax[0] + rMax * ux, cMax[1] + rMax * uy, cMax[2] + rMax * uz };
                            double refStepM = Math.Max(0.0005, Math.Min(0.0015, aLen * 1.5));
                            double[] p3 = { p2[0] + refStepM * ax, p2[1] + refStepM * ay, p2[2] + refStepM * az };

                            double[] s1 = ToSheetCoordinatesFast(tData, p1, mathUtility, xform);
                            double[] s2 = ToSheetCoordinatesFast(tData, p2, mathUtility, xform);
                            double[] s3 = ToSheetCoordinatesFast(tData, p3, mathUtility, xform);

                            bool CheckAndAcceptChamfer(DisplayDimension created, string via)
                            {
                                if (created == null) return false;
                                Dimension dimObj = created.GetDimension2(0);
                                double m = -1;
                                if (dimObj != null)
                                {
                                    double cLen = 0, cAng = 0;
                                    if (dimObj.GetSystemChamferValues(ref cLen, ref cAng) && cLen > 0)
                                        m = Math.Abs(cLen) * 1000.0;
                                    else
                                        m = Math.Abs(dimObj.SystemValue) * 1000.0;
                                }
                                measuredSketchChamferMm = m;
                                if (m > 0 && Math.Abs(m - chamfer.SizeMm) <= 0.08)
                                {
                                    ApplyChamferQuantityPrefix(created, count);
                                    Logger.Info(string.Format(CultureInfo.InvariantCulture,
                                        "[CHAMFER] Native AddChamferDim succeeded via {0} ({1:F2} mm, qty={2}) on {3}",
                                        via, m, count, view.GetName2()));
                                    return true;
                                }
                                model.ClearSelection2(true);
                                if ((created.GetAnnotation() as Annotation)?.Select3(false, null) == true)
                                    model.Extension.DeleteSelection2(0);
                                return false;
                            }

                            if (s1 != null && s2 != null && s3 != null)
                            {
                                double coneMidX = 0.5 * (s1[0] + s2[0]), coneMidY = 0.5 * (s1[1] + s2[1]);
                                double cylMidX = 0.5 * (s2[0] + s3[0]), cylMidY = 0.5 * (s2[1] + s3[1]);

                                // 2A. Try pure SILHOUETTEEDGE / EDGE SelectByID2 (NO "" fallback!) with exact 2D sheet coords.
                                bool sil1 = false, sil2 = false;
                                foreach (var marks in new[] { new[] { 0, 0 }, new[] { 1, 2 } })
                                {
                                    model.ClearSelection2(true);
                                    sil1 = model.Extension.SelectByID2("", "SILHOUETTEEDGE", coneMidX, coneMidY, 0, false, marks[0], null, 0) ||
                                           model.Extension.SelectByID2("", "EDGE", coneMidX, coneMidY, 0, false, marks[0], null, 0);
                                    sil2 = sil1 && (model.Extension.SelectByID2("", "SILHOUETTEEDGE", cylMidX, cylMidY, 0, true, marks[1], null, 0) ||
                                                    model.Extension.SelectByID2("", "EDGE", cylMidX, cylMidY, 0, true, marks[1], null, 0));
                                    if (sil2 && CheckAndAcceptChamfer(drawing.AddChamferDim(textX, textY, 0) as DisplayDimension, "PureSilCoord"))
                                        return true;
                                }

                                // 2B. Create two CONNECTED view-sketch overlay lines in view.GetSketch() with shared vertex k2.
                                double[] k1 = ToSheetCoordinates(mathUtility, sheetToSketch, new[] { s1[0], s1[1], 0.0 });
                                double[] k2 = ToSheetCoordinates(mathUtility, sheetToSketch, new[] { s2[0], s2[1], 0.0 });
                                double[] k3 = ToSheetCoordinates(mathUtility, sheetToSketch, new[] { s3[0], s3[1], 0.0 });
                                if (k1 != null && k2 != null && k3 != null)
                                {
                                    SketchManager skMgr = model.SketchManager;
                                    bool prevAddToDb = skMgr.AddToDB;
                                    SketchSegment bevelSeg = null, refSeg = null;
                                    try
                                    {
                                        // AddToDB = false allows SolidWorks to auto-merge the shared vertex k2
                                        // so bevelSeg and refSeg form a true connected corner for AddChamferDim!
                                        skMgr.AddToDB = false;
                                        bevelSeg = skMgr.CreateLine(k1[0], k1[1], 0.0, k2[0], k2[1], 0.0) as SketchSegment;
                                        refSeg = skMgr.CreateLine(k2[0], k2[1], 0.0, k3[0], k3[1], 0.0) as SketchSegment;
                                        if (bevelSeg != null) { bevelSeg.Color = 0; bevelSeg.Width = (int)swLineWeights_e.swLW_THIN; }
                                        if (refSeg != null) { refSeg.Color = 0; refSeg.Width = (int)swLineWeights_e.swLW_THIN; }
                                    }
                                    finally
                                    {
                                        skMgr.AddToDB = prevAddToDb;
                                    }

                                    bool sameSk = bevelSeg != null && refSeg != null &&
                                        object.Equals(bevelSeg.GetSketch(), viewSketch) &&
                                        object.Equals(refSeg.GetSketch(), viewSketch);
                                    bool segSelOk = false;
                                    int segSelCount = 0;
                                    string bName = bevelSeg?.GetName() ?? "";
                                    string rName = refSeg?.GetName() ?? "";
                                    bool sketchDimPlaced = false;

                                    if (bevelSeg != null && refSeg != null)
                                    {
                                        // Explicitly merge the shared corner endpoints if AddToDB=false didn't snap them.
                                        try
                                        {
                                            SketchPoint bp = (bevelSeg as SketchLine)?.GetEndPoint2() as SketchPoint;
                                            SketchPoint rp = (refSeg as SketchLine)?.GetStartPoint2() as SketchPoint;
                                            if (bp != null && rp != null && !object.Equals(bp, rp))
                                            {
                                                model.ClearSelection2(true);
                                                if (bp.Select4(false, null) && rp.Select4(true, null))
                                                    model.SketchAddConstraints("sgMERGEPOINTS");
                                            }
                                        }
                                        catch { }

                                        // Try multiple SolidWorks selection styles:
                                        // (i) Select4(append, null) — standard for SketchSegment (no View SelectData!)
                                        // (ii) SelectByID2 by segment name + exact 2D sheet click point
                                        // (iii) SelectByID2 by "Name@ViewName" + exact 2D sheet click point
                                        // (iv) SelectByID2 by "" + "SKETCHSEGMENT" + exact 2D sheet click point
                                        string vName = view.GetName2();
                                        var selectors = new Tuple<string, Func<int, bool>, Func<int, bool>>[]
                                        {
                                            Tuple.Create<string, Func<int, bool>, Func<int, bool>>("SegSelect4Null",
                                                m => bevelSeg.Select4(false, null),
                                                m => refSeg.Select4(true, null)),
                                            Tuple.Create<string, Func<int, bool>, Func<int, bool>>("SegByName",
                                                m => model.Extension.SelectByID2(bName, "SKETCHSEGMENT", coneMidX, coneMidY, 0, false, m, null, 0),
                                                m => model.Extension.SelectByID2(rName, "SKETCHSEGMENT", cylMidX, cylMidY, 0, true, m, null, 0)),
                                            Tuple.Create<string, Func<int, bool>, Func<int, bool>>("SegByQualName",
                                                m => model.Extension.SelectByID2(bName + "@" + vName, "SKETCHSEGMENT", coneMidX, coneMidY, 0, false, m, null, 0),
                                                m => model.Extension.SelectByID2(rName + "@" + vName, "SKETCHSEGMENT", cylMidX, cylMidY, 0, true, m, null, 0)),
                                            Tuple.Create<string, Func<int, bool>, Func<int, bool>>("SegByCoord",
                                                m => model.Extension.SelectByID2("", "SKETCHSEGMENT", coneMidX, coneMidY, 0, false, m, null, 0),
                                                m => model.Extension.SelectByID2("", "SKETCHSEGMENT", cylMidX, cylMidY, 0, true, m, null, 0))
                                        };

                                        foreach (var sel in selectors)
                                        {
                                            foreach (var marks in new[] { new[] { 0, 0 }, new[] { 1, 2 } })
                                            {
                                                model.ClearSelection2(true);
                                                bool sA = sel.Item2(marks[0]);
                                                bool sB = sA && sel.Item3(marks[1]);
                                                if (sB)
                                                {
                                                    segSelOk = true;
                                                    segSelCount = selection.GetSelectedObjectCount2(-1);
                                                    DisplayDimension created = drawing.AddChamferDim(textX, textY, 0) as DisplayDimension;
                                                    if (CheckAndAcceptChamfer(created, sel.Item1 + "(" + marks[0] + "," + marks[1] + ")"))
                                                    {
                                                        sketchDimPlaced = true;
                                                        return true;
                                                    }
                                                }
                                            }
                                        }

                                        // If graphics updates were frozen during generation, briefly enable graphics redraw
                                        // ONCE for the 2D hit-test of SKETCHSEGMENT / SILHOUETTEEDGE, then immediately re-freeze.
                                        ModelView mv = model.ActiveView as ModelView;
                                        bool wasFrozen = mv != null && !mv.EnableGraphicsUpdate;
                                        if (wasFrozen)
                                        {
                                            try
                                            {
                                                mv.EnableGraphicsUpdate = true;
                                                model.GraphicsRedraw2();
                                                foreach (var typeStr in new[] { "SKETCHSEGMENT", "SILHOUETTEEDGE" })
                                                {
                                                    model.ClearSelection2(true);
                                                    bool sA = model.Extension.SelectByID2("", typeStr, coneMidX, coneMidY, 0, false, 0, null, 0);
                                                    bool sB = sA && model.Extension.SelectByID2("", typeStr, cylMidX, cylMidY, 0, true, 0, null, 0);
                                                    if (sB && CheckAndAcceptChamfer(drawing.AddChamferDim(textX, textY, 0) as DisplayDimension, "Redraw+" + typeStr))
                                                    {
                                                        sketchDimPlaced = true;
                                                        return true;
                                                    }
                                                }
                                            }
                                            finally
                                            {
                                                try { mv.EnableGraphicsUpdate = false; } catch { }
                                            }
                                        }
                                    }

                                    diagInfo = string.Format(CultureInfo.InvariantCulture,
                                        "silPick={0}/{1}, segCreated={2}/{3}, sameSk={4}, segSel={5}({6}), names={7}/{8}",
                                        sil1, sil2, bevelSeg != null, refSeg != null, sameSk, segSelOk, segSelCount, bName, rName);

                                    if (!sketchDimPlaced)
                                    {
                                        model.ClearSelection2(true);
                                        if (bevelSeg != null) bevelSeg.Select4(false, null);
                                        if (refSeg != null) refSeg.Select4(true, null);
                                        model.Extension.DeleteSelection2(0);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Attempt 3: Split-seam STEP cone whose slant is a real B-rep line edge + adjacent reference edge.
            ViewEdgeSnapshot snap = viewEdgeCache != null ? viewEdgeCache.Get(view) : ViewEdgeSnapshot.Build(view, null);
            var candidateRefEdges = new List<Edge>();
            foreach (Edge te in targetEdges)
            {
                Edge mapped = view.GetCorrespondingEntity(te) as Edge;
                if (mapped != null) candidateRefEdges.Add(mapped);
            }
            foreach (Face2 cf in coneFaces)
            {
                Array cfEdges = cf.GetEdges() as Array;
                if (cfEdges == null) continue;
                foreach (Edge e in cfEdges.OfType<Edge>())
                {
                    Edge mapped = view.GetCorrespondingEntity(e) as Edge;
                    if (mapped != null && !candidateRefEdges.Contains(mapped))
                        candidateRefEdges.Add(mapped);
                }
            }
            foreach (CachedLineEdge bevelLine in snap.Lines)
            {
                if (bevelLine.Edge == null) continue;
                Array adj = bevelLine.Edge.GetTwoAdjacentFaces2() as Array;
                if (adj == null || !adj.OfType<Face2>().Any(MatchesChamferCone)) continue;
                Entity bevelEnt = (Entity)(object)bevelLine.Edge;
                foreach (Edge refEdge in candidateRefEdges)
                {
                    Entity refEnt = (Entity)(object)refEdge;
                    if (TryPairChamferDim("Line+Rim",
                        () => view.SelectEntity(bevelEnt, false) || bevelEnt.Select4(false, data),
                        () => view.SelectEntity(refEnt, true) || refEnt.Select4(true, data)))
                        return true;
                }
            }

            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "[CHAMFER] Native AddChamferDim returned null on {0} (sil={1}, coneSil={2}, sketchMeasured={3:F3} vs expected={4:F3}; {5})",
                view.GetName2(), silhouettes.Count, coneSilhouettes.Count, measuredSketchChamferMm, chamfer.SizeMm, diagInfo));
            model.ClearSelection2(true);
            return false;
        }

        private static int GetChamferConeAxis(ChamferInfo chamfer)
        {
            if (chamfer?.TargetEdges == null) return -1;
            foreach (Edge e in chamfer.TargetEdges.OfType<Edge>())
            {
                Curve c = null;
                try
                {
                    c = e.GetCurve() as Curve;
                    double[] cp = c != null && c.IsCircle() ? c.CircleParams as double[] : null;
                    if (cp != null && cp.Length >= 6)
                    {
                        double[] axes = { Math.Abs(cp[3]), Math.Abs(cp[4]), Math.Abs(cp[5]) };
                        int idx = Array.IndexOf(axes, axes.Max());
                        if (axes[idx] >= 0.999) return idx;
                    }
                }
                finally
                {
                    if (c != null) { try { Marshal.ReleaseComObject(c); } catch { } }
                }
            }
            return -1;
        }

        private static void AddNativeChamferDimensions(DrawingDoc drawing, ModelDoc2 model, ModelDoc2 source,
            GeometryInfo geometry, TransitionCache transitions, List<string> failures, string modelPath, MathUtility mathUtility,
            CylinderInfo cachedTurningAxis = null, ViewEdgeCache viewEdgeCache = null)
        {
            var sizes = new HashSet<double>();
            var chamferTargetEdgeSet = new HashSet<object>();
            foreach (ChamferInfo chamfer in geometry.Chamfers)
                if (chamfer?.TargetEdges != null)
                    foreach (object target in chamfer.TargetEdges)
                        if (target != null) chamferTargetEdgeSet.Add(target);

            // Count distinct planar bevel chamfer faces per bevel-diagonal length so native
            // prismatic chamfer dimensions get accurate quantity callouts (e.g. "4 - C2").
            Dictionary<double, int> planarChamferCounts = CountPlanarChamfersByBevelLength(source, transitions);
            int LookupPlanarChamferCount(double lengthKeyMm)
            {
                int total = 0;
                foreach (var kv in planarChamferCounts)
                    if (Math.Abs(kv.Key - lengthKeyMm) <= 0.05) total += kv.Value;
                if (total > 0) return total;
                // Fallback to native SolidWorks ChamferFeatureData2 edge counts when available.
                double legMm = lengthKeyMm / Math.Sqrt(2.0);
                int nativeTotal = geometry.Chamfers
                    .Where(c => c != null && !c.IsAround && Math.Abs(c.SizeMm - legMm) <= 0.08)
                    .Sum(c => Math.Max(1, c.EdgeCount));
                return Math.Max(1, nativeTotal);
            }

            View sheet = drawing.GetFirstView() as View;
            var allOrthoViews = new List<View>();
            for (View view = sheet?.GetNextView() as View; view != null; view = view.GetNextView() as View)
            {
                if (!IsDimensionView(view)) continue;
                allOrthoViews.Add(view);
                var outline = view.GetOutline() as double[];
                List<CachedLineEdge> cachedLines = viewEdgeCache != null
                    ? viewEdgeCache.Get(view).Lines
                    : ViewEdgeSnapshot.Build(view, transitions).Lines;
                if (outline == null || cachedLines == null || cachedLines.Count == 0 || !drawing.ActivateView(view.GetName2())) continue;
                var mappedChamferEdges = new HashSet<object>();
                foreach (object target in chamferTargetEdgeSet)
                {
                    Entity corresponding = target as Entity == null ? null : view.GetCorrespondingEntity(target) as Entity;
                    if (corresponding != null) mappedChamferEdges.Add(corresponding);
                }
                var selection = model.SelectionManager as SelectionMgr;
                var data = selection?.CreateSelectData();
                if (data == null) continue;
                data.View = view;
                bool SamePoint(double[] a, double[] b)
                {
                    if (a == null || b == null) return false;
                    double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
                    return dx * dx + dy * dy + dz * dz < 1e-14;
                }
                var bevelEdges = new HashSet<Edge>();
                foreach (CachedLineEdge line in cachedLines)
                {
                    Edge edge = line.Edge;
                    if (mappedChamferEdges.Contains(edge) || chamferTargetEdgeSet.Contains(edge))
                    {
                        bevelEdges.Add(edge);
                        continue;
                    }
                    var faces = edge.GetTwoAdjacentFaces2() as Array;
                    if (faces != null && faces.OfType<Face2>().Any(face => transitions.FaceKind(face) == 1))
                        bevelEdges.Add(edge);
                }
                if (bevelEdges.Count == 0) continue;

                var transform = view.ModelToViewTransform?.ArrayData as double[];
                if (transform == null || transform.Length < 9) continue;

                // Pre-compute 2D directions & squared lengths from ALREADY-CACHED StartPointM/EndPointM.
                // ZERO COM calls inside the O(bevels * lines) reference matching loop!
                var lineData = new List<Tuple<CachedLineEdge, double, double, double>>(cachedLines.Count);
                foreach (CachedLineEdge line in cachedLines)
                {
                    double[] a = line.StartPointM;
                    double[] b = line.EndPointM;
                    if (a == null || b == null) continue;
                    double dx = b[0] - a[0], dy = b[1] - a[1], dz = b[2] - a[2];
                    double vx = dx * transform[0] + dy * transform[3] + dz * transform[6];
                    double vy = dx * transform[1] + dy * transform[4] + dz * transform[7];
                    double lenSq = vx * vx + vy * vy;
                    lineData.Add(Tuple.Create(line, vx, vy, lenSq));
                }

                // Pre-filter non-bevel, non-blend reference lines ONCE per view.
                var validRefPool = new List<Tuple<CachedLineEdge, double, double, double>>(lineData.Count);
                foreach (var entry in lineData)
                {
                    Edge refEdge = entry.Item1.Edge;
                    if (!bevelEdges.Contains(refEdge) && !transitions.IsEdge(refEdge, true))
                        validRefPool.Add(entry);
                }
                // Sort longest first once so we don't re-sort on every bevel edge.
                validRefPool.Sort((p, q) => q.Item4.CompareTo(p.Item4));

                foreach (var bevelEntry in lineData)
                {
                    CachedLineEdge bevelLine = bevelEntry.Item1;
                    Edge edge = bevelLine.Edge;
                    if (!bevelEdges.Contains(edge)) continue;
                    if (bevelLine.StartPointM == null || bevelLine.EndPointM == null || !(edge is Entity bevel)) continue;
                    double ddx = bevelLine.EndPointM[0] - bevelLine.StartPointM[0];
                    double ddy = bevelLine.EndPointM[1] - bevelLine.StartPointM[1];
                    double ddz = bevelLine.EndPointM[2] - bevelLine.StartPointM[2];
                    double lengthKey = Math.Round(Math.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz) * 1000, 3);
                    if (sizes.Contains(lengthKey)) continue;
                    double bvx = bevelEntry.Item2, bvy = bevelEntry.Item3, bLenSq = bevelEntry.Item4;
                    double[] bStart = bevelLine.StartPointM;
                    double[] bEnd = bevelLine.EndPointM;

                    foreach (var refEntry in validRefPool)
                    {
                        double rvx = refEntry.Item2, rvy = refEntry.Item3, rLenSq = refEntry.Item4;
                        double lengthProduct = Math.Sqrt(rLenSq * bLenSq);
                        if (lengthProduct < 1e-14 ||
                            Math.Abs(rvx * bvy - rvy * bvx) < lengthProduct * 0.05)
                            continue;
                        CachedLineEdge refLine = refEntry.Item1;
                        if (!SamePoint(refLine.StartPointM, bStart) && !SamePoint(refLine.EndPointM, bStart) &&
                            !SamePoint(refLine.StartPointM, bEnd) && !SamePoint(refLine.EndPointM, bEnd))
                            continue;

                        model.ClearSelection2(true);
                        if (!(refLine.Edge is Entity reference) || !(view.SelectEntity(bevel, false) || bevel.Select4(false, data)) ||
                            !(view.SelectEntity(reference, true) || reference.Select4(true, data))) continue;
                        DisplayDimension createdChamfer = drawing.AddChamferDim(
                            outline[2] + 0.006, outline[3] + 0.008 + sizes.Count * 0.006, 0) as DisplayDimension;
                        if (createdChamfer == null) continue;
                        ApplyChamferQuantityPrefix(createdChamfer, LookupPlanarChamferCount(lengthKey));
                        sizes.Add(lengthKey);
                        break;
                    }
                }
            }
            model.ClearSelection2(true);

            // Handle ALL conical/cylindrical chamfers (both lathe-turned parts AND cylindrical bosses/pins
            // on prismatic/hybrid parts like C12!), grouped by (SizeMm, AngleDegrees) for quantity callouts.
            var conicalGroups = geometry.Chamfers
                .Where(c => c != null && c.SizeMm > 0 && c.IsAround)
                .GroupBy(c => string.Format(CultureInfo.InvariantCulture, "{0:F2}|{1:F1}",
                    Math.Round(c.SizeMm, 2), Math.Round(c.AngleDegrees, 1)))
                .ToList();

            bool anyConicalPlaced = false;
            int conicalLane = 0;
            foreach (var group in conicalGroups)
            {
                List<ChamferInfo> groupItems = group.ToList();
                ChamferInfo rep = groupItems[0];
                int qty = groupItems.Sum(c => Math.Max(1, c.EdgeCount));
                int coneAxis = GetChamferConeAxis(rep);
                if (coneAxis < 0 && cachedTurningAxis != null) coneAxis = TurningAxisIndex(cachedTurningAxis);

                // Find orthographic views where the cone's axis lies in the view plane (profile views).
                var profileViews = allOrthoViews
                    .Where(v =>
                    {
                        double[] t = v.ModelToViewTransform?.ArrayData as double[];
                        if (t == null || t.Length < 9) return false;
                        if (coneAxis < 0) return true;
                        return GetProjectedAxis(t, 0) == coneAxis || GetProjectedAxis(t, 1) == coneAxis;
                    })
                    .OrderByDescending(v => coneAxis >= 0 && GetProjectedAxis(v.ModelToViewTransform?.ArrayData as double[], 0) == coneAxis)
                    .ToList();

                bool groupPlaced = false;

                // 1. Try REAL NATIVE SolidWorks Chamfer Dimension (AddChamferDim) across EVERY chamfer in the group!
                foreach (View v in profileViews)
                {
                    if (groupPlaced) break;
                    var box = v.GetOutline() as double[];
                    if (box == null) continue;
                    foreach (ChamferInfo candidateChamfer in groupItems)
                    {
                        double[] anchor = FindChamferTargetPoint(candidateChamfer, v, mathUtility);
                        double textX = anchor != null
                            ? Math.Max(box[0] + 0.004, Math.Min(box[2] + 0.008, anchor[0] + 0.006))
                            : box[2] + 0.008;
                        double textY = box[3] + 0.010 + conicalLane * 0.007;
                        if (TryAddNativeConicalChamferDimension(drawing, model, v, candidateChamfer, qty, textX, textY, mathUtility, viewEdgeCache))
                        {
                            groupPlaced = true;
                            anyConicalPlaced = true;
                            conicalLane++;
                            break;
                        }
                    }
                }

                // 2. Fallback to JIS leader note ONLY if SolidWorks refused native AddChamferDim on every profile view.
                if (!groupPlaced)
                {
                    foreach (View v in profileViews)
                    {
                        var box = v.GetOutline() as double[];
                        if (box == null) continue;
                        double[] attachmentPoint = FindChamferTargetPoint(rep, v, mathUtility);
                        if (attachmentPoint == null) continue;
                        object target = null;
                        bool targetIsViewEntity = false;
                        foreach (object edgeObject in rep.TargetEdges ?? new object[0])
                        {
                            if (edgeObject == null) continue;
                            object corresponding = v.GetCorrespondingEntity(edgeObject);
                            if (corresponding is Edge)
                            {
                                target = corresponding;
                                targetIsViewEntity = true;
                                break;
                            }
                        }
                        if (target == null)
                        {
                            foreach (object edgeObject in rep.TargetEdges ?? new object[0])
                            {
                                Edge edge = edgeObject as Edge;
                                Array adjacent = edge?.GetTwoAdjacentFaces2() as Array;
                                Face2 coneFace = adjacent?.OfType<Face2>()
                                    .FirstOrDefault(face => (face.GetSurface() as Surface)?.IsCone() == true);
                                if (coneFace != null && v.GetCorrespondingEntity(coneFace) != null)
                                {
                                    target = coneFace;
                                    break;
                                }
                            }
                        }
                        if (target == null) continue;
                        string callout = (qty > 1 ? qty.ToString(CultureInfo.InvariantCulture) + " - " : string.Empty) +
                            FormatChamferCallout(rep);
                        double noteWidth = Math.Max(0.008, callout.Length * 0.002);
                        double noteX = Math.Max(box[0] + 0.002,
                            Math.Min(box[2] - noteWidth - 0.002, attachmentPoint[0] - noteWidth / 2.0));
                        if (AddJisLeaderNote(model, drawing, callout, target, noteX,
                            box[3] + 0.010 + conicalLane * 0.007, failures, modelPath, v, targetIsViewEntity, attachmentPoint))
                        {
                            groupPlaced = true;
                            anyConicalPlaced = true;
                            conicalLane++;
                            break;
                        }
                    }
                }
            }

            if (geometry.Chamfers.Count > 0 && sizes.Count == 0 && !anyConicalPlaced)
                failures.Add("SolidWorks could not create a native chamfer dimension or attach a measured chamfer callout to the profile view.");
        }

        private static SilhouetteEdge FindChamferSilhouetteEdge(View view, ChamferInfo chamfer,
            MathUtility mathUtility, out double[] anchor)
        {
            anchor = null;
            if (view == null || chamfer?.TargetEdges == null) return null;
            var targetEdges = chamfer.TargetEdges.OfType<Edge>().ToList();
            var coneFaces = targetEdges.SelectMany(edge => (edge.GetTwoAdjacentFaces2() as Array)?.OfType<Face2>() ?? Enumerable.Empty<Face2>())
                .Where(face => (face.GetSurface() as Surface)?.IsCone() == true).ToList();
            if (coneFaces.Count == 0) return null;
            var visible = GetVisiblePartEntities(view, swViewEntityType_e.swViewEntityType_SilhouetteEdge)
                ?.OfType<SilhouetteEdge>().ToList();
            if (visible == null) return null;

            var candidates = new List<Tuple<SilhouetteEdge, double[]>>();
            foreach (SilhouetteEdge silhouette in visible)
            {
                Face2 silhouetteFace = silhouette.GetFace() as Face2;
                if (silhouetteFace == null || (silhouetteFace.GetSurface() as Surface)?.IsCone() != true) continue;
                bool sameFace = coneFaces.Any(face => object.Equals(face, silhouetteFace));
                if (!sameFace)
                {
                    Array faceEdges = silhouetteFace.GetEdges() as Array;
                    sameFace = faceEdges != null && targetEdges.Any(target => faceEdges.OfType<Edge>().Any(edge => object.Equals(edge, target)));
                }
                if (!sameFace) continue;

                double[] start = (silhouette.GetStartPoint() as MathPoint)?.ArrayData as double[];
                double[] end = (silhouette.GetEndPoint() as MathPoint)?.ArrayData as double[];
                if (start == null || end == null) continue;
                double[] a = ToSheetCoordinates(mathUtility, view.ModelToViewTransform, start);
                double[] b = ToSheetCoordinates(mathUtility, view.ModelToViewTransform, end);
                if (a == null || b == null) continue;
                candidates.Add(Tuple.Create(silhouette, new[] { (a[0] + b[0]) / 2.0, (a[1] + b[1]) / 2.0 }));
            }
            var selected = candidates.OrderByDescending(item => item.Item2[1]).FirstOrDefault();
            if (selected == null) return null;
            anchor = selected.Item2;
            return selected.Item1;
        }
        private static double[] FindChamferTargetPoint(ChamferInfo chamfer, View view, MathUtility mathUtility)
        {
            if (chamfer?.TargetEdges == null || view == null || mathUtility == null) return null;
            foreach (Edge edge in chamfer.TargetEdges.OfType<Edge>())
            {
                Array circle = (edge.GetCurve() as Curve)?.CircleParams as Array;
                if (circle == null || circle.Length < 7) continue;
                double cx = Convert.ToDouble(circle.GetValue(0), CultureInfo.InvariantCulture);
                double cy = Convert.ToDouble(circle.GetValue(1), CultureInfo.InvariantCulture);
                double cz = Convert.ToDouble(circle.GetValue(2), CultureInfo.InvariantCulture);
                double nx = Convert.ToDouble(circle.GetValue(3), CultureInfo.InvariantCulture);
                double ny = Convert.ToDouble(circle.GetValue(4), CultureInfo.InvariantCulture);
                double nz = Convert.ToDouble(circle.GetValue(5), CultureInfo.InvariantCulture);
                double radius = Math.Abs(Convert.ToDouble(circle.GetValue(6), CultureInfo.InvariantCulture));
                double norm = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (norm <= 1e-12 || radius <= 0) continue;
                nx /= norm; ny /= norm; nz /= norm;

                double rx = 0, ry = 0, rz = 0;
                if (Math.Abs(nz) < 0.9) rz = 1;
                else ry = 1;
                double ux = ny * rz - nz * ry;
                double uy = nz * rx - nx * rz;
                double uz = nx * ry - ny * rx;
                double uNorm = Math.Sqrt(ux * ux + uy * uy + uz * uz);
                if (uNorm <= 1e-12) continue;
                ux /= uNorm; uy /= uNorm; uz /= uNorm;
                double vx = ny * uz - nz * uy;
                double vy = nz * ux - nx * uz;
                double vz = nx * uy - ny * ux;

                // Analytic approach: the highest-Y point on a projected circle is at the angle
                // where dY/dθ = 0, i.e. the point along the view's "up" direction (Y-axis of the sheet).
                // This eliminates the 72-iteration loop of COM calls and replaces it with one projection.
                // The view's Y-axis in model space = column 1 of ModelToViewTransform (3x3 rotation block).
                double[] xfData = view.ModelToViewTransform?.ArrayData as double[];
                double[] best = null;
                if (xfData != null && xfData.Length >= 9)
                {
                    // Sheet Y direction mapped back to model space (view rows 0,1,2 of column 1).
                    double syX = xfData[1], syY = xfData[4], syZ = xfData[7];
                    // The circle point that maximises sheet-Y is cx + radius*(u·ŝy)*u/|u·ŝy| + ...
                    // Easier: project the "up" direction onto the circle's local frame.
                    double pu = ux * syX + uy * syY + uz * syZ;
                    double pv = vx * syX + vy * syY + vz * syZ;
                    double len = Math.Sqrt(pu * pu + pv * pv);
                    if (len > 1e-12)
                    {
                        // Topmost point on circle in model coords.
                        double cos = pu / len, sin = pv / len;
                        var topPoint = new[]
                        {
                            cx + radius * (ux * cos + vx * sin),
                            cy + radius * (uy * cos + vy * sin),
                            cz + radius * (uz * cos + vz * sin)
                        };
                        best = ToSheetCoordinates(mathUtility, view.ModelToViewTransform, topPoint);
                    }
                }
                if (best == null)
                {
                    // Fallback: 8 sample points (instead of 72) for degenerate transforms.
                    for (int i = 0; i < 8; i++)
                    {
                        double angle = 2.0 * Math.PI * i / 8.0;
                        double cos = Math.Cos(angle), sin = Math.Sin(angle);
                        var modelPoint = new[]
                        {
                            cx + radius * (ux * cos + vx * sin),
                            cy + radius * (uy * cos + vy * sin),
                            cz + radius * (uz * cos + vz * sin)
                        };
                        double[] projected = ToSheetCoordinates(mathUtility, view.ModelToViewTransform, modelPoint);
                        if (projected != null && (best == null || projected[1] > best[1])) best = projected;
                    }
                }
                if (best != null) return best;
            }
            return null;
        }
        private static string FormatChamferCallout(ChamferInfo chamfer)
        {
            string length = Math.Abs(chamfer.SizeMm).ToString("0.###", CultureInfo.InvariantCulture);
            double angle = Math.Abs(chamfer.AngleDegrees);
            if (Math.Abs(angle - 45.0) <= 0.5) return "C" + length;
            return length + " X " + angle.ToString("0.###", CultureInfo.InvariantCulture) + "°";
        }
        private static string GetCounterboreSize(double clearanceDiameterMm)
        {
            var standards = new[]
            {
                new { Size = "M3", Clearance = 3.4 }, new { Size = "M4", Clearance = 4.5 },
                new { Size = "M5", Clearance = 5.5 }, new { Size = "M6", Clearance = 6.6 },
                new { Size = "M8", Clearance = 9.0 }, new { Size = "M10", Clearance = 11.0 },
                new { Size = "M12", Clearance = 13.5 }, new { Size = "M16", Clearance = 17.5 }
            };
            var match = standards.FirstOrDefault(s => Math.Abs(s.Clearance - clearanceDiameterMm) <= 0.15);
            return match == null ? "COUNTERBORE" : match.Size;
        }
    }
}






