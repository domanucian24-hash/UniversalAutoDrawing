using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ISldWorks = SolidWorks.Interop.sldworks.ISldWorks;
using UAD.Drawing.Sheets;

namespace UAD.UI.Forms
{
    public sealed class MainForm : Form
    {
        private sealed class PaperOption
        {
            public string Name { get; private set; }
            public int Code { get; private set; }
            public bool Portrait { get; private set; }
            public PaperOption(string name, int code, bool portrait = false) { Name = name; Code = code; Portrait = portrait; }
            public override string ToString() { return Name; }
        }

        private readonly CheckedListBox models = new CheckedListBox();
        private readonly TextBox partPath = new TextBox();
        private readonly ComboBox paper = new ComboBox();
        private readonly TextBox output = new TextBox();
        private readonly TextBox pdfOutput = new TextBox();
        private readonly CheckBox makePdf = new CheckBox();
        private readonly CheckBox useJis = new CheckBox();
        private readonly Label status = new Label();
        private readonly Label elapsedTime = new Label();
        private readonly ProgressBar drawingProgress = new ProgressBar();
        private object swApp;
        private const string OutputSettingsKey = @"Software\UniversalAutoDrawing\Output";
        private string drawingFolder;
        private bool pdfOutputCustomized;
        private bool updatingPdfOutput;
        private bool isRefreshingModels;
        private readonly List<string> modelPaths = new List<string>();

        private sealed class SwRefreshResult
        {
            public object App { get; set; }
            public string ActivePath { get; set; }
            public List<string> Paths { get; set; }
        }

        public MainForm()
        {
            Text = "Universal Auto Drawing";
            Width = 760;
            Height = 610;
            MinimumSize = new System.Drawing.Size(620, 470);
            StartPosition = FormStartPosition.CenterScreen;
            BuildLayout();
        }

        private void BuildLayout()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 7 };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var header = new Label { Text = "Each selected part gets its own drawing file. For multiple parts, the Save drawing path sets the output folder.", AutoSize = true, MaximumSize = new System.Drawing.Size(700, 0), Padding = new Padding(0, 0, 0, 8) };
            root.Controls.Add(header, 0, 0);

            var partRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 0, 0, 8) };
            partRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            partRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            partRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            partRow.Controls.Add(new Label { Text = "Part file:", AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, 0, 0);
            partPath.Dock = DockStyle.Fill;
            partPath.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                AddPartFiles(new[] { partPath.Text.Trim().Trim('"') });
            };
            partRow.Controls.Add(partPath, 1, 0);
            var addPart = new Button { Text = "Add part…", AutoSize = true };
            addPart.Click += (s, e) => ChoosePartFiles();
            partRow.Controls.Add(addPart, 2, 0);
            root.Controls.Add(partRow, 0, 1);

            models.Dock = DockStyle.Fill;
            models.CheckOnClick = true;
            root.Controls.Add(models, 0, 2);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(0, 8, 0, 4) };
            var refresh = new Button { Text = "Refresh from SolidWorks", AutoSize = true };
            refresh.Click += (s, e) => RefreshModels(true);
            actions.Controls.Add(refresh);
            var refreshSelected = new Button { Text = "Refresh selected parts", AutoSize = true };
            refreshSelected.Click += (s, e) => RefreshSelectedParts();
            actions.Controls.Add(refreshSelected);
            actions.Controls.Add(new Label { Text = "Sheet size:", AutoSize = true, Padding = new Padding(10, 7, 0, 0) });
            paper.DropDownStyle = ComboBoxStyle.DropDownList;
            paper.Items.Add(new PaperOption("A4 landscape", 6));
            paper.Items.Add(new PaperOption("A4 portrait (C10 reference)", 7, true));
            paper.Items.Add(new PaperOption("A3 landscape", 8));
            // The supplied C13 reference uses a larger landscape sheet with
            // several projected views and coordinate dimensions. A3 leaves
            // room for the automatic dimensions and the title block.
            paper.SelectedIndex = 2;
            paper.Width = 150;
            actions.Controls.Add(paper);
            makePdf.Text = "Also export PDF";
            makePdf.AutoSize = true;
            makePdf.Padding = new Padding(8, 6, 0, 0);
            actions.Controls.Add(makePdf);
            useJis.Text = "Apply JIS B 0001:2019 drawing rules";
            useJis.Checked = true;
            useJis.AutoSize = true;
            useJis.Padding = new Padding(8, 6, 0, 0);
            actions.Controls.Add(useJis);
            root.Controls.Add(actions, 0, 3);

            var outputRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 8, 0, 0) };
            outputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            outputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            outputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            outputRow.Controls.Add(new Label { Text = "Save drawing:", AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, 0, 0);
            output.Dock = DockStyle.Fill;
            outputRow.Controls.Add(output, 1, 0);
            var browse = new Button { Text = "Browse…", AutoSize = true };
            browse.Click += (s, e) => ChooseOutput();
            outputRow.Controls.Add(browse, 2, 0);
            root.Controls.Add(outputRow, 0, 4);

            var pdfRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 8, 0, 0) };
            pdfRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pdfRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pdfRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pdfRow.Controls.Add(new Label { Text = "Save PDF to:", AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, 0, 0);
            pdfOutput.Dock = DockStyle.Fill;
            pdfOutput.TextChanged += (s, e) => { if (!updatingPdfOutput) pdfOutputCustomized = true; };
            pdfRow.Controls.Add(pdfOutput, 1, 0);
            var browsePdf = new Button { Text = "Browse…", AutoSize = true };
            browsePdf.Click += (s, e) => ChoosePdfFolder();
            pdfRow.Controls.Add(browsePdf, 2, 0);
            root.Controls.Add(pdfRow, 0, 5);

            var footer = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(0, 10, 0, 0) };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            status.Text = "Connect to SolidWorks and refresh the model list.";
            status.AutoSize = false;
            status.Dock = DockStyle.Fill;
            status.AutoEllipsis = true;
            status.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            status.Padding = new Padding(0, 7, 8, 0);
            footer.Controls.Add(status, 0, 0);
            elapsedTime.Text = "Elapsed: 0.0 s";
            elapsedTime.AutoSize = true;
            elapsedTime.Padding = new Padding(4, 7, 8, 0);
            footer.Controls.Add(elapsedTime, 1, 0);
            drawingProgress.Minimum = 0;
            drawingProgress.Maximum = 100;
            drawingProgress.Value = 0;
            drawingProgress.Width = 160;
            drawingProgress.Height = 18;
            drawingProgress.Margin = new Padding(4, 7, 8, 0);
            drawingProgress.Visible = false;
            footer.Controls.Add(drawingProgress, 2, 0);
            var generate = new Button { Text = "Create drawing", AutoSize = true };
            generate.Click += (s, e) => GenerateDrawing(generate);
            footer.Controls.Add(generate, 3, 0);
            root.Controls.Add(footer, 0, 6);
            RestoreOutputFolders();
            Shown += (s, e) => RefreshModels(false);
        }

        private async void RefreshModels(bool showNotification)
        {
            if (isRefreshingModels) return;
            isRefreshingModels = true;
            UseWaitCursor = true;
            status.Text = "Connecting to SolidWorks…";
            try
            {
                SwRefreshResult result = await RunOnStaThread(() =>
                {
                    var connection = new UAD.Input.Services.SolidWorksConnection();
                    if (!connection.Connect(false)) throw new InvalidOperationException(connection.LastError ?? "Could not connect to SolidWorks.");
                    ISldWorks app = connection.Application;
                    SolidWorks.Interop.sldworks.ModelDoc2 doc = app.ActiveDoc as SolidWorks.Interop.sldworks.ModelDoc2;
                    if (doc == null) throw new InvalidOperationException("Open a part or assembly in SolidWorks first.");
                    string activePath = Convert.ToString(doc.GetPathName());
                    if (string.IsNullOrWhiteSpace(activePath) || !File.Exists(activePath))
                        throw new InvalidOperationException("Save the active SolidWorks document before creating its drawing.");

                    var found = new List<string>();
                    string extension = Path.GetExtension(activePath);
                    if (string.Equals(extension, ".sldprt", StringComparison.OrdinalIgnoreCase)) found.Add(activePath);
                    else if (string.Equals(extension, ".sldasm", StringComparison.OrdinalIgnoreCase))
                    {
                        Array components = (doc as SolidWorks.Interop.sldworks.AssemblyDoc)?.GetComponents(true) as Array;
                        if (components != null)
                        {
                            foreach (object item in components)
                            {
                                try
                                {
                                    SolidWorks.Interop.sldworks.Component2 component = item as SolidWorks.Interop.sldworks.Component2;
                                    if (component == null) continue;
                                    string path = Convert.ToString(component.GetPathName());
                                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase)) found.Add(path);
                                }
                                catch { }
                            }
                        }
                    }
                    else throw new InvalidOperationException("The active document must be a SolidWorks part or assembly.");

                    return new SwRefreshResult
                    {
                        App = app,
                        ActivePath = activePath,
                        Paths = found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
                    };
                });

                if (IsDisposed) return;
                swApp = result.App;
                modelPaths.Clear();
                modelPaths.AddRange(result.Paths);
                models.Items.Clear();
                foreach (string path in modelPaths) models.Items.Add(path, true);
                if (string.IsNullOrWhiteSpace(output.Text) || string.Equals(output.Text, drawingFolder, StringComparison.OrdinalIgnoreCase))
                    output.Text = GetDefaultDrawingPath(result.ActivePath);
                SetDefaultPdfOutput(Path.GetDirectoryName(output.Text));
                status.Text = modelPaths.Count == 0 ? "No saved part components were found." : modelPaths.Count + " saved part(s) found. All are selected.";
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                status.Text = showNotification ? ex.Message :
                    "SolidWorks list unavailable; you can still refresh or add saved part files.";
                if (showNotification)
                    AutoClosingMessageBox.Show(this, ex.Message, "SolidWorks connection", MessageBoxIcon.Information);
            }
            finally
            {
                isRefreshingModels = false;
                if (!IsDisposed) UseWaitCursor = false;
            }
        }

        private static Task<T> RunOnStaThread<T>(Func<T> work)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try { completion.TrySetResult(work()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return completion.Task;
        }

        private void RefreshSelectedParts()
        {
            models.Items.Clear();
            modelPaths.Clear();
            partPath.Clear();
            status.Text = "Parts list cleared.";
        }

        private string GetDefaultDrawingPath(string part)
        {
            return Path.Combine(drawingFolder ?? Path.GetDirectoryName(part),
                Path.GetFileNameWithoutExtension(part) + "_Drawing.SLDDRW");
        }

        private void RestoreOutputFolders()
        {
            try
            {
                using (var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(OutputSettingsKey))
                {
                    drawingFolder = settings?.GetValue("DrawingFolder") as string;
                    if (string.IsNullOrWhiteSpace(drawingFolder)) drawingFolder = null;
                    output.Text = drawingFolder ?? string.Empty;
                    var pdfFolder = settings?.GetValue("PdfFolder") as string;
                    if (!string.IsNullOrWhiteSpace(pdfFolder))
                    {
                        pdfOutput.Text = pdfFolder;
                        pdfOutputCustomized = true;
                    }
                    else SetDefaultPdfOutput(drawingFolder);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
        }

        private static void RememberOutputFolder(string name, string folder)
        {
            try
            {
                using (var settings = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(OutputSettingsKey))
                    settings?.SetValue(name, folder);
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
        }

        private void ChooseOutput()
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Filter = "SolidWorks Drawing (*.SLDDRW)|*.SLDDRW";
                dialog.DefaultExt = "SLDDRW";
                dialog.AddExtension = true;
                if (Directory.Exists(drawingFolder)) dialog.InitialDirectory = drawingFolder;
                if (!string.IsNullOrWhiteSpace(output.Text) &&
                    !string.Equals(output.Text, drawingFolder, StringComparison.OrdinalIgnoreCase))
                    dialog.FileName = output.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    output.Text = dialog.FileName;
                    drawingFolder = Path.GetDirectoryName(dialog.FileName);
                    RememberOutputFolder("DrawingFolder", drawingFolder);
                    SetDefaultPdfOutput(Path.GetDirectoryName(output.Text));
                }
            }
        }

        private void ChoosePdfFolder()
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Choose the folder for exported PDF drawings.";
                dialog.ShowNewFolderButton = true;
                if (Directory.Exists(pdfOutput.Text)) dialog.SelectedPath = pdfOutput.Text;
                else if (!string.IsNullOrWhiteSpace(output.Text))
                {
                    string defaultFolder = Path.Combine(Path.GetDirectoryName(output.Text), "PDF");
                    if (Directory.Exists(defaultFolder)) dialog.SelectedPath = defaultFolder;
                }
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    pdfOutput.Text = dialog.SelectedPath;
                    pdfOutputCustomized = true;
                    RememberOutputFolder("PdfFolder", dialog.SelectedPath);
                }
            }
        }

        private void SetDefaultPdfOutput(string drawingFolder)
        {
            if (pdfOutputCustomized || string.IsNullOrWhiteSpace(drawingFolder)) return;
            updatingPdfOutput = true;
            pdfOutput.Text = Path.Combine(drawingFolder, "PDF");
            updatingPdfOutput = false;
        }

        private void ChoosePartFiles()
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Filter = "Part files (*.SLDPRT;*.STEP;*.STP)|*.SLDPRT;*.STEP;*.STP|SolidWorks Part (*.SLDPRT)|*.SLDPRT|STEP files (*.STEP;*.STP)|*.STEP;*.STP";
                dialog.CheckFileExists = true;
                dialog.Multiselect = true;
                string current = partPath.Text.Trim().Trim('"');
                if (File.Exists(current)) dialog.InitialDirectory = Path.GetDirectoryName(current);
                if (dialog.ShowDialog(this) == DialogResult.OK) AddPartFiles(dialog.FileNames);
            }
        }

        private void AddPartFiles(string[] paths)
        {
            var valid = paths.Where(path => File.Exists(path) &&
                new[] { ".sldprt", ".step", ".stp" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToList();
            if (valid.Count != paths.Length)
            {
                AutoClosingMessageBox.Show(this, "Choose existing .SLDPRT, .STEP or .STP files.",
                    "Part file", MessageBoxIcon.Information);
            }
            foreach (string path in valid) AddModel(Path.GetFullPath(path));
            if (valid.Count > 0)
                partPath.Text = valid.Count == 1 ? valid[0] : string.Empty;
        }

        private void AddModel(string path)
        {
            if (modelPaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) return;
            modelPaths.Add(path);
            models.Items.Add(path, true);
            output.Text = GetDefaultDrawingPath(path);
            SetDefaultPdfOutput(Path.GetDirectoryName(output.Text));
            status.Text = modelPaths.Count + " saved part(s) selected.";
        }

        private async void GenerateDrawing(Button generate)
        {
            var selected = models.CheckedItems.Cast<string>().ToList();
            if (selected.Count == 0) { AutoClosingMessageBox.Show(this, "Select at least one part.", "Create drawing", MessageBoxIcon.Information); return; }
            if (string.IsNullOrWhiteSpace(output.Text)) { ChooseOutput(); if (string.IsNullOrWhiteSpace(output.Text)) return; }
            if (string.Equals(output.Text, drawingFolder, StringComparison.OrdinalIgnoreCase))
                output.Text = GetDefaultDrawingPath(selected[0]);
            if (makePdf.Checked && string.IsNullOrWhiteSpace(pdfOutput.Text))
                SetDefaultPdfOutput(Path.GetDirectoryName(output.Text));
            if (selected.Count == 1 && File.Exists(output.Text) &&
                MessageBox.Show(this, "The drawing file already exists. Replace it?", "Confirm overwrite",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            generate.Enabled = false;
            UseWaitCursor = true;
            drawingProgress.Value = 0;
            drawingProgress.Visible = true;
            elapsedTime.Text = "Elapsed: 0.0 s";
            var elapsed = Stopwatch.StartNew();
            try
            {
                UpdateDrawingProgress("0% Starting drawing creation");
                var selectedPaper = (PaperOption)paper.SelectedItem;
                string drawingPath = output.Text;
                string pdfPath = pdfOutput.Text;
                bool exportPdf = makePdf.Checked;
                bool jis = useJis.Checked;
                var progress = new Progress<string>(message =>
                    UpdateDrawingProgress(message, elapsed.Elapsed));
                string result = await GenerateInBackground(selected, drawingPath, selectedPaper,
                    exportPdf, jis, pdfPath, progress);
                elapsed.Stop();
                string elapsedText = FormatElapsedTime(elapsed.Elapsed);
                bool allSaved = selected.Count == 1 || result.StartsWith("Saved " + selected.Count + " of " + selected.Count + " drawings.", StringComparison.Ordinal);
                string completionMessage = allSaved
                    ? "Đã hoàn thành thiết kế 2D. Các bản vẽ đã được lưu và đóng trong SolidWorks."
                    : "Đã hoàn tất một phần thiết kế 2D. Xem kết quả và các mục cần xử lý bên dưới.";
                AutoClosingMessageBox.Show(this, completionMessage + Environment.NewLine +
                    "Thời gian thiết kế: " + elapsedText + Environment.NewLine + Environment.NewLine + result,
                    allSaved ? "Thiết kế 2D hoàn tất" : "Thiết kế 2D chưa hoàn tất", allSaved ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                if (selected.Count == 1) status.Text = "100% Drawing created in " + elapsedText + ".";
                else status.Text = "100% Saved " + selected.Count + " drawings in " + elapsedText + ".";
                elapsedTime.Text = "Elapsed: " + elapsedText;
            }
            catch (Exception ex)
            {
                elapsed.Stop();
                elapsedTime.Text = "Elapsed: " + FormatElapsedTime(elapsed.Elapsed);
                AutoClosingMessageBox.Show(this, ex.Message, "Drawing failed", MessageBoxIcon.Error);
                status.Text = "Drawing failed. See the message for details.";
            }
            finally { elapsed.Stop(); UseWaitCursor = false; generate.Enabled = true; drawingProgress.Visible = false; }
        }

        private static Task<string> GenerateInBackground(List<string> parts, string drawingPath,
            PaperOption paper, bool exportPdf, bool jis, string pdfPath, IProgress<string> progress)
        {
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try
                {
                    // Reuse the running SolidWorks session (0s startup, no duplicate-session journal warning).
                    // Auto-launches SolidWorks if it is not open yet.
                    var connection = new UAD.Input.Services.SolidWorksConnection();
                    progress.Report("0% Connecting to SolidWorks (auto-starting if not open)...");
                    if (!connection.Connect(true))
                        throw new InvalidOperationException(connection.LastError ?? "Could not connect to SolidWorks.");
                    ISldWorks app = connection.Application;
                    string result = new DrawingSheetManager().Generate(app, parts, drawingPath, paper.Code,
                        exportPdf, progress.Report, jis, paper.Portrait, pdfPath);
                    completion.TrySetResult(result);
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return completion.Task;
        }
        private void UpdateDrawingProgress(string message, TimeSpan? elapsed = null)
        {
            status.Text = message ?? string.Empty;
            int marker = status.Text.IndexOf('%');
            int percent;
            if (marker > 0 && int.TryParse(status.Text.Substring(0, marker), out percent))
            {
                drawingProgress.Value = Math.Max(drawingProgress.Minimum,
                    Math.Min(drawingProgress.Maximum, percent));
                drawingProgress.Visible = true;
            }
            if (elapsed.HasValue)
                elapsedTime.Text = "Elapsed: " + FormatElapsedTime(elapsed.Value);
            status.Refresh();
            elapsedTime.Refresh();
            drawingProgress.Refresh();
        }

        private static string FormatElapsedTime(TimeSpan elapsed)
        {
            return elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
        }
    }
}
