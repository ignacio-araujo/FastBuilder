using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FastBuilder
{
    class MainForm : Form
    {
        readonly Settings settings = new Settings();
        KbInfo kb;
        EnvInfo env;
        GxInstall gx;
        KbData data;
        Analysis analysis;
        readonly List<GxObj> manual = new List<GxObj>();
        readonly HashSet<long> excludedChanged = new HashSet<long>();
        readonly HashSet<long> excludedMains = new HashSet<long>();
        List<MainItem> currentMains = new List<MainItem>();
        BuildRun run;
        ResourceMonitor mon;
        readonly Timer uiTimer = new Timer { Interval = 500 };
        bool busy, fillingGrid;
        readonly List<string> logLines = new List<string>();

        ComboBox cboKb, cboEnv, cboGx;
        Button btnBrowse, btnOpen, btnGxBrowse;
        Label lblInfo;
        TabControl tabs;
        TabPage tabChanges, tabFull, tabProgress, tabOpt;
        Button btnAnalyze, btnAdd, btnBuildMains, btnAllMains, btnNoMains;
        TextBox txtAdd;
        Label lblNotes, lblSelection;
        DataGridView gridChanged, gridMains;
        RadioButton rbAll, rbRebuild;
        Button btnFull;
        Label lblFullInfo;
        Label lblTitle, lblPct, lblElapsed, lblRemain, lblEnd, lblPhase, lblNow, lblSpec, lblGen, lblComp, lblWarn, lblErr, lblCpu, lblCpuGx, lblCpuSql, lblRam, lblSlow;
        ProgressBar bar;
        ListBox lstErrors;
        TextBox txtLog;
        Button btnCancel, btnOpenLog, btnOpenFolder;
        TextBox txtDiag;
        Button btnSniffOff, btnSniffOn, btnDiag;
        ToolStripStatusLabel stLabel;
        SplitContainer splitChanges, splitProgress;
        ComboBox cboDesde;
        LinkLabel lnkHidden;

        static readonly int[] DesdeHoras = { 24, 72, 168, 720, 0 };

        DateTime? SinceUtc()
        {
            int i = cboDesde == null ? 2 : Math.Max(0, cboDesde.SelectedIndex);
            return DesdeHoras[i] == 0 ? (DateTime?)null : DateTime.UtcNow.AddHours(-DesdeHoras[i]);
        }

        static readonly Color Accent = Color.FromArgb(0, 99, 177);
        static readonly Color Warn = Color.FromArgb(255, 244, 206);

        public MainForm()
        {
            Text = "FastBuilder";
            Font = new Font("Segoe UI", 9f);
            Size = new Size(1240, 820);
            MinimumSize = new Size(1000, 680);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildTop();
            BuildTabs();
            var ss = new StatusStrip();
            stLabel = new ToolStripStatusLabel("Listo") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            ss.Items.Add(stLabel);
            Controls.Add(ss);

            uiTimer.Tick += (s, e) => Tick();
            uiTimer.Start();
            Shown += async (s, e) =>
            {
                // Las proporciones se fijan cuando la ventana ya tiene tamaño
                splitChanges.SplitterDistance = (int)(splitChanges.Width * 0.58);
                splitProgress.SplitterDistance = (int)(splitProgress.Width * 0.38);
                await Startup();
            };
            FormClosing += OnClosingForm;
        }

        // ------------------------------------------------------------------ armado de la ventana

        void BuildTop()
        {
            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 132, ColumnCount = 4, RowCount = 4, Padding = new Padding(10, 8, 10, 4) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            for (int i = 0; i < 4; i++) top.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));

            cboKb = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
            btnBrowse = new Button { Text = "Buscar…", Dock = DockStyle.Fill };
            btnOpen = new Button { Text = "Abrir KB", Dock = DockStyle.Fill };
            cboEnv = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
            cboGx = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
            btnGxBrowse = new Button { Text = "Otra carpeta…", Dock = DockStyle.Fill };
            lblInfo = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };

            top.Controls.Add(L("KB:"), 0, 0); top.Controls.Add(cboKb, 1, 0); top.Controls.Add(btnBrowse, 2, 0); top.Controls.Add(btnOpen, 3, 0);
            top.Controls.Add(L("Ambiente:"), 0, 1); top.Controls.Add(cboEnv, 1, 1);
            top.Controls.Add(L("GeneXus:"), 0, 2); top.Controls.Add(cboGx, 1, 2); top.Controls.Add(btnGxBrowse, 2, 2);
            top.Controls.Add(lblInfo, 0, 3); top.SetColumnSpan(lblInfo, 4);
            Controls.Add(top);

            btnBrowse.Click += (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = "Elegí la carpeta de la KB (la que tiene knowledgebase.connection)", SelectedPath = cboKb.Text })
                    if (d.ShowDialog(this) == DialogResult.OK) { cboKb.Text = d.SelectedPath; var _ = OpenKb(d.SelectedPath); }
            };
            btnOpen.Click += async (s, e) => await OpenKb(cboKb.Text);
            cboKb.SelectionChangeCommitted += async (s, e) => { if (cboKb.SelectedItem != null) await OpenKb(cboKb.SelectedItem.ToString()); };
            cboEnv.SelectionChangeCommitted += async (s, e) =>
            {
                env = cboEnv.SelectedItem as EnvInfo;
                if (kb != null && env != null) settings["Ambiente|" + kb.Dir] = env.Name;
                await LoadData();
            };
            cboGx.SelectionChangeCommitted += (s, e) => { gx = cboGx.SelectedItem as GxInstall; if (gx != null) settings["GeneXus"] = gx.Dir; };
            btnGxBrowse.Click += (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = "Carpeta de instalación de GeneXus X Ev3 (la que tiene GeneXus.exe y Genexus.Tasks.targets)" })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    var g = GxInstall.TryCreate(d.SelectedPath);
                    if (g == null) { MessageBox.Show(this, "En esa carpeta no hay un GeneXus X (falta GeneXus.exe o Genexus.Tasks.targets).", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                    cboGx.Items.Insert(0, g); cboGx.SelectedIndex = 0; gx = g; settings["GeneXus"] = g.Dir;
                }
            };
        }

        static Label L(string t) => new Label { Text = t, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

        void BuildTabs()
        {
            tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 5) };
            tabChanges = new TabPage("Cambios: build de lo modificado");
            tabFull = new TabPage("Build completo");
            tabProgress = new TabPage("Progreso");
            tabOpt = new TabPage("Optimización");
            tabs.TabPages.AddRange(new[] { tabChanges, tabFull, tabProgress, tabOpt });
            Controls.Add(tabs);
            tabs.BringToFront();
            BuildChangesTab();
            BuildFullTab();
            BuildProgressTab();
            BuildOptTab();
        }

        void BuildChangesTab()
        {
            // Fila 1: qué cambios mirar. Fila 2: agregar un objeto a mano y buildear.
            var bar1 = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(6, 6, 6, 0), WrapContents = false };
            btnAnalyze = new Button { Text = "↻ Analizar cambios", AutoSize = true, Height = 28 };
            cboDesde = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170, Margin = new Padding(3, 5, 3, 3) };
            cboDesde.Items.AddRange(new object[] { "Últimas 24 horas", "Últimos 3 días", "Últimos 7 días", "Últimos 30 días", "Todo lo pendiente" });
            int desde;
            cboDesde.SelectedIndex = int.TryParse(settings["Desde"], out desde) && desde >= 0 && desde < cboDesde.Items.Count ? desde : 2;
            lnkHidden = new LinkLabel { AutoSize = true, Margin = new Padding(10, 9, 3, 3), Visible = false };
            bar1.Controls.AddRange(new Control[] { btnAnalyze, new Label { Text = "Mostrar cambios de:", AutoSize = true, Margin = new Padding(16, 9, 3, 3) }, cboDesde, lnkHidden });

            var bar2 = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(6, 2, 6, 0), WrapContents = false };
            txtAdd = new TextBox { Width = 260, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.CustomSource, Margin = new Padding(3, 6, 3, 3) };
            btnAdd = new Button { Text = "Agregar objeto", AutoSize = true, Height = 28 };
            btnBuildMains = new Button { Text = "▶  Buildear mains marcados", AutoSize = true, Height = 30, BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(24, 2, 3, 3) };
            lblSelection = new Label { AutoSize = true, Margin = new Padding(10, 10, 3, 3) };
            bar2.Controls.AddRange(new Control[] { new Label { Text = "Objeto:", AutoSize = true, Margin = new Padding(3, 9, 0, 3) }, txtAdd, btnAdd, btnBuildMains, lblSelection });
            cboDesde.SelectionChangeCommitted += (s, e) => { settings["Desde"] = cboDesde.SelectedIndex.ToString(); Analyze(); };
            lnkHidden.LinkClicked += (s, e) => { cboDesde.SelectedIndex = cboDesde.Items.Count - 1; settings["Desde"] = cboDesde.SelectedIndex.ToString(); Analyze(); };

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
            splitChanges = split;
            var g1 = new GroupBox { Text = "Objetos modificados después de su última especificación", Dock = DockStyle.Fill, Padding = new Padding(6) };
            var g2 = new GroupBox { Text = "Mains a buildear (sugeridos automáticamente)", Dock = DockStyle.Fill, Padding = new Padding(6) };
            gridChanged = NewGrid();
            gridChanged.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "✓", Width = 32 });
            AddCols(gridChanged, "Objeto:200", "Tipo:85", "Motivo:130", "Cambiado:80", "Especificado:80", "Mains:105", "Espec. (hist.):80");
            gridMains = NewGrid();
            gridMains.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "✓", Width = 32 });
            AddCols(gridMains, "Main:220", "Tipo:85", "Lo afecta:230", "Compilado:90");
            var mainsBtns = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34 };
            btnAllMains = new Button { Text = "Marcar todos", AutoSize = true };
            btnNoMains = new Button { Text = "Desmarcar todos", AutoSize = true };
            mainsBtns.Controls.AddRange(new Control[] { btnAllMains, btnNoMains });
            g1.Controls.Add(gridChanged);
            g2.Controls.Add(gridMains);
            g2.Controls.Add(mainsBtns);
            split.Panel1.Controls.Add(g1);
            split.Panel2.Controls.Add(g2);

            lblNotes = new Label { Dock = DockStyle.Bottom, Height = 58, BackColor = Warn, Padding = new Padding(8, 6, 8, 6), Visible = false };

            tabChanges.Controls.Add(split);
            tabChanges.Controls.Add(lblNotes);
            tabChanges.Controls.Add(bar2);
            tabChanges.Controls.Add(bar1);

            btnAnalyze.Click += async (s, e) => await LoadData();
            btnAdd.Click += (s, e) => AddManual();
            txtAdd.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddManual(); } };
            btnBuildMains.Click += (s, e) => StartMains();
            btnAllMains.Click += (s, e) => { excludedMains.Clear(); FillMains(); };
            btnNoMains.Click += (s, e) => { foreach (var m in currentMains) excludedMains.Add(m.Obj.Key); FillMains(); };
            gridChanged.CurrentCellDirtyStateChanged += (s, e) => { if (gridChanged.IsCurrentCellDirty) gridChanged.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            gridMains.CurrentCellDirtyStateChanged += (s, e) => { if (gridMains.IsCurrentCellDirty) gridMains.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            gridChanged.CellValueChanged += (s, e) =>
            {
                if (fillingGrid || e.RowIndex < 0 || e.ColumnIndex != 0) return;
                var c = (ChangedItem)gridChanged.Rows[e.RowIndex].Tag;
                if ((bool)gridChanged.Rows[e.RowIndex].Cells[0].Value) excludedChanged.Remove(c.Obj.Key); else excludedChanged.Add(c.Obj.Key);
                FillMains();
            };
            gridMains.CellValueChanged += (s, e) =>
            {
                if (fillingGrid || e.RowIndex < 0 || e.ColumnIndex != 0) return;
                var m = (MainItem)gridMains.Rows[e.RowIndex].Tag;
                if ((bool)gridMains.Rows[e.RowIndex].Cells[0].Value) excludedMains.Remove(m.Obj.Key); else excludedMains.Add(m.Obj.Key);
                UpdateSelectionLabel();
            };
        }

        static DataGridView NewGrid()
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = SystemColors.Window,
                BorderStyle = BorderStyle.None, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None, MultiSelect = false
            };
            g.RowTemplate.Height = 22;
            return g;
        }

        /// <summary>Columnas de texto en formato "Título:ancho"; la última ocupa el resto.</summary>
        static void AddCols(DataGridView g, params string[] cols)
        {
            foreach (var c in cols)
            {
                int i = c.LastIndexOf(':');
                g.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = c.Substring(0, i), Width = int.Parse(c.Substring(i + 1)), ReadOnly = true, SortMode = DataGridViewColumnSortMode.Automatic });
            }
            g.Columns[g.Columns.Count - 1].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        }

        void BuildFullTab()
        {
            var p = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 6 };
            rbAll = new RadioButton { Text = "Build All: especifica, genera y compila lo que GeneXus detecte como cambiado (lo de siempre después de un Update All)", AutoSize = true, Checked = true };
            rbRebuild = new RadioButton { Text = "Rebuild All: fuerza todo (horas). Solo si hace falta regenerar todo el ambiente.", AutoSize = true };
            btnFull = new Button { Text = "▶  Iniciar", Width = 180, Height = 34, BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font(Font, FontStyle.Bold) };
            lblFullInfo = new Label { AutoSize = true, MaximumSize = new Size(900, 0), Padding = new Padding(0, 14, 0, 0) };
            p.Controls.Add(rbAll); p.Controls.Add(rbRebuild); p.Controls.Add(btnFull); p.Controls.Add(lblFullInfo);
            tabFull.Controls.Add(p);
            btnFull.Click += (s, e) => StartFull(rbRebuild.Checked ? BuildMode.RebuildAll : BuildMode.BuildAll);
        }

        void BuildProgressTab()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14, 10, 14, 8), ColumnCount = 1, RowCount = 6 };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

            lblTitle = new Label { Dock = DockStyle.Fill, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), Text = "Sin build en curso", TextAlign = ContentAlignment.MiddleLeft };
            bar = new ProgressBar { Dock = DockStyle.Fill, Maximum = 1000, Style = ProgressBarStyle.Continuous };
            lblPct = new Label { Dock = DockStyle.Fill, Font = new Font(Font.FontFamily, 11f), TextAlign = ContentAlignment.MiddleLeft };

            var stats = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 5 };
            for (int i = 0; i < 6; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, i % 2 == 0 ? 11 : 22));
            for (int i = 0; i < 5; i++) stats.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
            Func<string, Label> val = n => new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), AutoEllipsis = true };
            lblElapsed = val("e"); lblRemain = val("r"); lblEnd = val("f"); lblPhase = val("p"); lblNow = val("n");
            lblSpec = val("s"); lblGen = val("g"); lblComp = val("c"); lblWarn = val("w"); lblErr = val("x");
            lblCpu = val("cpu"); lblCpuGx = val("gx"); lblCpuSql = val("sql"); lblRam = val("ram"); lblSlow = val("slow");
            AddStat(stats, 0, 0, "Transcurrido", lblElapsed); AddStat(stats, 2, 0, "Restante (estimado)", lblRemain); AddStat(stats, 4, 0, "Termina aprox.", lblEnd);
            AddStat(stats, 0, 1, "Fase", lblPhase); AddStat(stats, 2, 1, "Ahora", lblNow); AddStat(stats, 4, 1, "Especificados", lblSpec);
            AddStat(stats, 0, 2, "Generados", lblGen); AddStat(stats, 2, 2, "Compilados", lblComp); AddStat(stats, 4, 2, "Warnings / errores", lblWarn);
            AddStat(stats, 0, 3, "CPU total", lblCpu); AddStat(stats, 2, 3, "CPU GeneXus", lblCpuGx); AddStat(stats, 4, 3, "CPU SQL Server", lblCpuSql);
            AddStat(stats, 0, 4, "RAM libre", lblRam); AddStat(stats, 2, 4, "Más lentos", lblSlow); stats.SetColumnSpan(lblSlow, 3);
            lblErr.Visible = false;

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
            splitProgress = split;
            lstErrors = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false, ForeColor = Color.DarkRed };
            txtLog = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, ReadOnly = true, Font = new Font("Consolas", 8.5f), BackColor = Color.FromArgb(250, 250, 250) };
            var gErr = new GroupBox { Text = "Errores", Dock = DockStyle.Fill };
            var gLog = new GroupBox { Text = "Salida de GeneXus", Dock = DockStyle.Fill };
            gErr.Controls.Add(lstErrors); gLog.Controls.Add(txtLog);
            split.Panel1.Controls.Add(gErr); split.Panel2.Controls.Add(gLog);

            var btns = new FlowLayoutPanel { Dock = DockStyle.Fill };
            btnCancel = new Button { Text = "■  Cancelar build", AutoSize = true, Height = 30, Enabled = false };
            btnOpenLog = new Button { Text = "Abrir log", AutoSize = true, Height = 30, Enabled = false };
            btnOpenFolder = new Button { Text = "Abrir carpeta de logs", AutoSize = true, Height = 30 };
            btns.Controls.AddRange(new Control[] { btnCancel, btnOpenLog, btnOpenFolder });

            root.Controls.Add(lblTitle, 0, 0); root.Controls.Add(bar, 0, 1); root.Controls.Add(lblPct, 0, 2);
            root.Controls.Add(stats, 0, 3); root.Controls.Add(split, 0, 4); root.Controls.Add(btns, 0, 5);
            tabProgress.Controls.Add(root);

            btnCancel.Click += (s, e) =>
            {
                if (run == null || !run.Running) return;
                if (MessageBox.Show(this, "¿Cancelar el build?\n\nLos objetos a medio generar se vuelven a generar en el próximo build.", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    Task.Run(() => run.Cancel());
            };
            btnOpenLog.Click += (s, e) => { if (run != null && File.Exists(run.LogFile)) Process.Start("notepad.exe", "\"" + run.LogFile + "\""); };
            btnOpenFolder.Click += (s, e) => { if (kb != null) Process.Start("explorer.exe", "\"" + Path.Combine(DataDir.For(kb.Name), "logs") + "\""); };
        }

        static void AddStat(TableLayoutPanel t, int col, int row, string title, Label value)
        {
            t.Controls.Add(new Label { Text = title, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray }, col, row);
            t.Controls.Add(value, col + 1, row);
        }

        void BuildOptTab()
        {
            var p = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 2 };
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            txtDiag = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9.5f), BackColor = SystemColors.Window };
            var btns = new FlowLayoutPanel { Dock = DockStyle.Fill };
            btnDiag = new Button { Text = "↻ Actualizar diagnóstico", AutoSize = true, Height = 30 };
            btnSniffOff = new Button { Text = "Acelerar SQL de la KB (parameter sniffing OFF)", AutoSize = true, Height = 30 };
            btnSniffOn = new Button { Text = "Volver al valor por defecto", AutoSize = true, Height = 30 };
            btns.Controls.AddRange(new Control[] { btnDiag, btnSniffOff, btnSniffOn });
            p.Controls.Add(txtDiag, 0, 0); p.Controls.Add(btns, 0, 1);
            tabOpt.Controls.Add(p);
            btnDiag.Click += async (s, e) => await RefreshDiag();
            btnSniffOff.Click += async (s, e) => await SetSniffing(false);
            btnSniffOn.Click += async (s, e) => await SetSniffing(true);
            tabs.SelectedIndexChanged += async (s, e) => { if (tabs.SelectedTab == tabOpt && txtDiag.Text.Length == 0) await RefreshDiag(); };
        }

        // ------------------------------------------------------------------ carga de KB y análisis

        async Task Startup()
        {
            var gxs = await Task.Run(() => GxInstall.Detect());
            foreach (var g in gxs) cboGx.Items.Add(g);
            var savedGx = settings["GeneXus"];
            gx = gxs.FirstOrDefault(g => string.Equals(g.Dir, savedGx, StringComparison.OrdinalIgnoreCase)) ?? gxs.FirstOrDefault(g => g.IsEv3) ?? gxs.FirstOrDefault();
            if (gx != null) cboGx.SelectedItem = gx;
            else Status("No encontré GeneXus X Ev3: elegí la carpeta con «Otra carpeta…».");

            foreach (var r in settings.Recent) cboKb.Items.Add(r);
            var start = Program.StartKb ?? settings.Recent.FirstOrDefault() ?? FindLikelyKb();
            if (!string.IsNullOrEmpty(start)) { cboKb.Text = start; await OpenKb(start); }
            else Status("Elegí la carpeta de la KB con «Buscar…».");
        }

        static string FindLikelyKb()
        {
            try
            {
                foreach (var root in new[] { @"C:\Models", @"C:\KBs", @"D:\Models" })
                    if (Directory.Exists(root))
                        foreach (var d in Directory.GetDirectories(root).OrderByDescending(Directory.GetLastWriteTimeUtc))
                            if (KbInfo.IsKbDir(d)) return d;
            }
            catch { }
            return null;
        }

        async Task OpenKb(string dir)
        {
            if (busy || string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                kb = KbInfo.Load(dir.Trim());
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            settings.AddRecent(kb.Dir);
            if (!cboKb.Items.Cast<object>().Any(o => string.Equals(o.ToString(), kb.Dir, StringComparison.OrdinalIgnoreCase))) cboKb.Items.Insert(0, kb.Dir);
            cboKb.Text = kb.Dir;
            Text = "FastBuilder — " + kb.Name;
            cboEnv.Items.Clear();
            foreach (var e in kb.Envs) cboEnv.Items.Add(e);
            var savedEnv = settings["Ambiente|" + kb.Dir];
            env = kb.Envs.FirstOrDefault(e => e.Name == savedEnv) ?? kb.GuessActiveEnv();
            cboEnv.SelectedItem = env;
            manual.Clear(); excludedChanged.Clear(); excludedMains.Clear();
            await LoadData();
        }

        async Task LoadData()
        {
            if (kb == null || env == null || busy) return;
            SetBusy(true);
            try
            {
                var k = kb; var e = env;
                data = await Task.Run(() => KbData.Load(k, e, msg => BeginInvoke((Action)(() => Status(msg)))));
                var ac = new AutoCompleteStringCollection();
                ac.AddRange(data.Objs.Values.Where(o => o.IsProgram).Select(o => o.QualifiedName).ToArray());
                txtAdd.AutoCompleteCustomSource = ac;
                Analyze();
                var nProg = data.Objs.Values.Count(o => o.IsProgram);
                Status($"{Fmt.Num(nProg)} objetos, {Fmt.Num(data.Objs.Values.Count(o => o.IsMain))} mains, {Fmt.Num(data.RspCount)} dll indexados. Último build: {Fmt.Local(data.LastBuildUtc)}.");
                await RefreshInfo();
                UpdateFullInfo();
            }
            catch (Exception ex)
            {
                Status("Error al leer la KB: " + ex.Message);
                MessageBox.Show(this, "No pude leer la KB:\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { SetBusy(false); }
        }

        void Analyze()
        {
            if (data == null) return;
            analysis = data.Analyze(manual, SinceUtc());
            lnkHidden.Visible = analysis.HiddenOlder > 0;
            lnkHidden.Text = $"+{Fmt.Num(analysis.HiddenOlder)} pendientes más viejos (ver todo)";
            fillingGrid = true;
            gridChanged.Rows.Clear();
            foreach (var c in analysis.Changed)
            {
                var o = c.Obj;
                var destinos = c.Mains.Count > 0
                    ? c.Mains.Count + (c.SinMain.Count > 0 ? $" + {c.SinMain.Count} directo" : "")
                    : c.SinMain.Count > 0 ? $"directo ({c.SinMain.Count})" : "ninguno";
                int i = gridChanged.Rows.Add(!excludedChanged.Contains(o.Key), o.QualifiedName, o.TypeName, c.Motivo, c.Manual ? "" : Fmt.Local(c.When), Fmt.Local(o.SpecUtc),
                    destinos, o.SpecSecs >= 1 ? Fmt.Dur(o.SpecSecs) : o.SpecSecs > 0 ? "< 1 s" : "");
                gridChanged.Rows[i].Tag = c;
                if (c.Destinos == 0 || c.SinMain.Any(w => !data.HasOwnRsp(w))) gridChanged.Rows[i].DefaultCellStyle.BackColor = Warn;
            }
            fillingGrid = false;
            lblNotes.Text = string.Join("\n", analysis.Notes);
            lblNotes.Visible = analysis.Notes.Count > 0;
            if (lblNotes.Visible)
            {
                var size = TextRenderer.MeasureText(lblNotes.Text, lblNotes.Font, new Size(Math.Max(200, lblNotes.Width - 16), 0), TextFormatFlags.WordBreak);
                lblNotes.Height = Math.Min(150, size.Height + 14);
            }
            FillMains();
            if (analysis.Changed.Count == 0)
                Status(analysis.HiddenOlder > 0
                    ? $"No hay cambios en {cboDesde.Text.ToLower()} sin buildear ({Fmt.Num(analysis.HiddenOlder)} más viejos ocultos). Escribí un objeto para buildearlo con sus mains."
                    : "No hay objetos modificados desde su última especificación. Escribí un objeto para buildearlo con sus mains.");
        }

        void FillMains()
        {
            currentMains = analysis == null ? new List<MainItem>() : data.Targets(SelectedChangedItems());
            fillingGrid = true;
            gridMains.Rows.Clear();
            foreach (var m in currentMains)
            {
                int i = gridMains.Rows.Add(!excludedMains.Contains(m.Obj.Key), m.Obj.QualifiedName, m.TipoTexto, m.PorTexto, Fmt.Local(m.DllUtc));
                gridMains.Rows[i].Tag = m;
                if (m.Directo)
                {
                    bool rsp = data.HasOwnRsp(m.Obj);
                    gridMains.Rows[i].DefaultCellStyle.BackColor = rsp ? Color.FromArgb(232, 242, 252) : Warn;
                    gridMains.Rows[i].Cells[3].ToolTipText = rsp
                        ? "No lo compila ningún main: se compila directo con su .rsp después del build."
                        : "No lo compila ningún main y nunca se compiló (no hay .rsp): agregalo a MegaCompilador con Objeto.Call().";
                }
            }
            fillingGrid = false;
            UpdateSelectionLabel();
        }

        List<MainItem> SelectedTargets() => currentMains.Where(m => !excludedMains.Contains(m.Obj.Key)).ToList();
        List<GxObj> SelectedMains() => SelectedTargets().Select(m => m.Obj).ToList();
        List<ChangedItem> SelectedChangedItems() => analysis == null ? new List<ChangedItem>() : analysis.Changed.Where(c => !excludedChanged.Contains(c.Obj.Key)).ToList();

        BuildPlan CurrentPlan() => BuildPlan.ForChanges(kb, env, gx, data, SelectedTargets(), SelectedChangedItems());

        void UpdateSelectionLabel()
        {
            if (data == null || kb == null) { lblSelection.Text = ""; btnBuildMains.Enabled = false; return; }
            var plan = CurrentPlan();
            int mains = plan.RealMains, otros = plan.Mains.Count - mains;
            lblSelection.Text = plan.Mains.Count == 0 ? "Nada marcado"
                : $"{mains} main{(mains == 1 ? "" : "s")}" + (otros > 0 ? $" + {otros} sin main" : "") + $" · estimado {Fmt.Dur(plan.EstimateSecs)}";
            btnBuildMains.Enabled = plan.Mains.Count > 0 && !busy && (run == null || !run.Running);
        }

        void AddManual()
        {
            if (data == null) return;
            var found = data.Find(txtAdd.Text).ToList();
            if (found.Count == 0) { Status($"No encontré «{txtAdd.Text}» (procedimiento, transacción, web panel o data provider)."); return; }
            if (found.Count > 1) { Status($"Hay {found.Count} objetos «{txtAdd.Text}»: escribilo con el módulo (Modulo.Objeto)."); return; }
            if (!manual.Contains(found[0])) manual.Add(found[0]);
            excludedChanged.Remove(found[0].Key);
            txtAdd.Clear();
            Analyze();
            var item = analysis.Changed.FirstOrDefault(c => c.Obj == found[0]);
            var nm = item?.Mains.Count ?? 0;
            Status(nm == 0
                ? $"Agregado {found[0].QualifiedName}: no tiene ningún main que lo compile (agregalo a un main comodín como MegaCompilador)."
                : $"Agregado {found[0].QualifiedName}: lo compilan {nm} main{(nm == 1 ? "" : "s")}.");
        }

        async Task RefreshInfo()
        {
            if (kb == null) return;
            var k = kb;
            var info = await Task.Run(() =>
            {
                var parts = new List<string> { $"SQL {k.SqlServer} · base {k.DbName}" };
                var ide = IdePids(k);
                parts.Add(ide.Count > 0 ? "KB abierta en el IDE: se puede buildear igual, pero no buildees desde el IDE al mismo tiempo" : "IDE: no tiene esta KB abierta");
                try
                {
                    var v = Sql.Scalar(k.ConnectionString, "SELECT CAST(value AS int) FROM sys.database_scoped_configurations WHERE name='PARAMETER_SNIFFING'");
                    if (v != null && Convert.ToInt32(v) == 1) parts.Add("SQL sin optimizar (ver pestaña Optimización)");
                    else if (v != null) parts.Add("SQL optimizado");
                }
                catch { }
                return Tuple.Create(string.Join("   ·   ", parts), ide.Count > 0);
            });
            lblInfo.Text = info.Item1;
            lblInfo.ForeColor = info.Item2 ? Color.FromArgb(160, 90, 0) : Color.DimGray;
        }

        static List<int> IdePids(KbInfo k)
        {
            var pids = new List<int>();
            try
            {
                var dt = Sql.Query(k.MasterConnectionString,
                    "SELECT DISTINCT host_process_id FROM sys.dm_exec_sessions WHERE database_id = DB_ID(@db) AND program_name LIKE 'GeneXus%' AND host_process_id IS NOT NULL", 30,
                    new SqlParameter("@db", k.DbName));
                foreach (DataRow r in dt.Rows)
                {
                    int pid = Convert.ToInt32(r[0]);
                    try { using (var p = Process.GetProcessById(pid)) if (p.ProcessName.Equals("GeneXus", StringComparison.OrdinalIgnoreCase)) pids.Add(pid); } catch { }
                }
            }
            catch { }
            return pids;
        }

        void UpdateFullInfo()
        {
            if (kb == null) return;
            var h = RunHistory.Load(kb).Where(x => x.Mode != "Mains" && x.Ok).OrderByDescending(x => x.When).Take(5).ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"Ambiente: {env?.Name}  →  {env?.WebDir}");
            sb.AppendLine("El progreso se ve en la pestaña Progreso: fase, objeto actual, cuánto falta y la hora estimada de fin.");
            if (h.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Builds completos anteriores con este programa:");
                foreach (var x in h) sb.AppendLine($"  {x.When:dd/MM HH:mm}  {x.Mode,-10}  {x.SpecN,5} especificados · {x.CompileMainsN,4} mains / {x.CompileDlls,5} dll compilados · {Fmt.Dur(x.TotalSecs)}");
            }
            lblFullInfo.Text = sb.ToString();
        }

        // ------------------------------------------------------------------ builds

        bool Preflight()
        {
            if (kb == null || env == null) { MessageBox.Show(this, "Primero abrí una KB.", Text); return false; }
            if (gx == null) { MessageBox.Show(this, "No hay instalación de GeneXus elegida.", Text); return false; }
            if (run != null && run.Running) { MessageBox.Show(this, "Ya hay un build en curso.", Text); return false; }
            if (!gx.IsEv3 && MessageBox.Show(this, $"El GeneXus elegido es {gx.Ver}, no X Ev3. ¿Seguir igual?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
            // Con el IDE abierto se puede buildear (GeneXus abre la KB desde varios procesos, como sus propios daemons).
            // Lo que no hay que hacer es buildear en los dos a la vez: si se ve un build de GeneXus corriendo, se avisa.
            var otros = GeneXusBuildProcesses();
            if (otros.Count > 0)
            {
                var r = MessageBox.Show(this,
                    $"Parece que hay un build de GeneXus corriendo ({string.Join(", ", otros)}), quizá en el IDE.\n\n" +
                    "Dos builds a la vez sobre la misma KB chocan. Esperá a que termine.\n\n¿Buildear igual?",
                    "Hay otro build corriendo", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) return false;
            }
            return true;
        }

        /// <summary>Procesos que solo existen mientras GeneXus buildea (daemons de especificación/generación, gxexec).</summary>
        static List<string> GeneXusBuildProcesses()
        {
            var l = new List<string>();
            foreach (var n in new[] { "SpecifierDaemon", "GeneratorDaemon", "GXExec" })
            {
                var ps = Process.GetProcessesByName(n);
                if (ps.Length > 0) l.Add($"{n} ×{ps.Length}");
                foreach (var p in ps) p.Dispose();
            }
            return l;
        }

        void StartMains()
        {
            var plan = CurrentPlan();
            if (plan.Mains.Count == 0) return;
            if (!Preflight()) return;
            var items = plan.Mains.Select(m => "  • " + m.QualifiedName + (m.IsMain ? "" : plan.Directos.Contains(m) ? "  (sin main: se compila directo)" : "  (solo especificar y generar)")).ToList();
            var lista = string.Join("\n", items.Take(15)) + (items.Count > 15 ? $"\n  … y {items.Count - 15} más" : "");
            if (MessageBox.Show(this, $"Build en una sola pasada (estimado {Fmt.Dur(plan.EstimateSecs)}):\n\n{lista}\n\n¿Empezar?", Text,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            Begin(plan);
        }

        void StartFull(BuildMode mode)
        {
            if (!Preflight()) return;
            int expected = mode == BuildMode.RebuildAll ? data?.Objs.Values.Count(o => o.IsProgram) ?? 0 : 0;
            var r = RunHistory.Defaults(RunHistory.Load(kb), mode);
            double est = expected > 0 ? r.PreSecs + expected * r.SpecPerObj + expected * r.DllsPerSpec * r.CompilePerDll : 0;
            var msg = mode == BuildMode.RebuildAll
                ? $"Rebuild All regenera TODO el ambiente {env.Name} ({Fmt.Num(expected)} objetos, estimado {Fmt.Dur(est)}).\n\n¿Seguro?"
                : $"Build All del ambiente {env.Name}.\n\nEl tiempo restante aparece cuando GeneXus calcula cuántos objetos va a especificar.\n\n¿Empezar?";
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.OKCancel, mode == BuildMode.RebuildAll ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.OK) return;
            var d = data;
            Begin(new BuildPlan { Mode = mode, Kb = kb, Env = env, Gx = gx, EstimateSecs = est, ExpectedSpec = expected, CountOutdatedDlls = d == null ? (Func<int>)null : d.CountOutdatedDlls });
        }

        void Begin(BuildPlan plan)
        {
            try
            {
                run = new BuildRun(plan);
                run.Begin();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "No pude iniciar MSBuild:\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                run = null;
                return;
            }
            if (mon == null) mon = new ResourceMonitor(kb.SqlServer);
            mon.TrackFrom(run.Start);
            logLines.Clear();
            txtLog.Clear();
            lstErrors.Items.Clear();
            lblTitle.Text = plan.Title + " — " + kb.Name;
            btnCancel.Enabled = true;
            btnOpenLog.Enabled = true;
            tabs.SelectedTab = tabProgress;
            SetBusy(true);
            Status("Build iniciado. Log: " + run.LogFile);
        }

        void Tick()
        {
            if (run == null) return;
            bool finished;
            var lines = run.Drain(out finished);
            if (lines.Count > 0)
            {
                logLines.AddRange(lines);
                if (logLines.Count > 3000) logLines.RemoveRange(0, logLines.Count - 2500);
                txtLog.Lines = logLines.Skip(Math.Max(0, logLines.Count - 600)).ToArray();
                txtLog.SelectionStart = txtLog.TextLength;
                txtLog.ScrollToCaret();
            }
            while (lstErrors.Items.Count < run.ErrorLines.Count) lstErrors.Items.Add(run.ErrorLines[lstErrors.Items.Count]);
            UpdateProgress();
            if (finished) OnFinished();
        }

        void UpdateProgress()
        {
            if (run == null) return;
            var eta = run.Estimate();
            bar.Value = (int)Math.Max(0, Math.Min(1000, eta.Fraction * 1000));
            lblPct.Text = $"{eta.Fraction * 100:0} %   ·   {eta.Progress}";
            lblElapsed.Text = Fmt.Clock(run.Elapsed);
            lblRemain.Text = run.End.HasValue ? "—" : eta.Remaining.HasValue ? "≈ " + Fmt.Dur(eta.Remaining.Value) : "calculando…";
            lblEnd.Text = run.End.HasValue ? run.End.Value.ToString("HH:mm") : eta.Remaining.HasValue ? (DateTime.Now + eta.Remaining.Value).ToString("HH:mm") : "—";
            lblPhase.Text = run.Phase;
            string now = "";
            if (run.Plan.Mode == BuildMode.Mains && run.MainCurrent != null && run.MainI > run.MainsDone) now = $"main {run.MainCurrent}";
            if (run.Phase == "Especificando" && run.SpecCurrent != null)
            {
                now = run.SpecCurrent;
                var o = data?.Find(run.SpecCurrent).FirstOrDefault();
                if (o != null && o.SpecSecs > 30) now += $"  (historial: {Fmt.Dur(o.SpecSecs)})";
            }
            else if (run.Phase == "Compilando" && run.CompileCurrent != null) now = run.CompileCurrent;
            lblNow.Text = now;
            lblSpec.Text = run.SpecN > 0 ? $"{run.SpecI} de {run.SpecN}" + (run.Plan.Mode == BuildMode.Mains && run.SpecLines > run.SpecI ? $" (total {run.SpecLines})" : "") : run.SpecLines > 0 ? run.SpecLines.ToString() : "—";
            lblGen.Text = run.GenObjs.Count > 0 ? $"{Fmt.Num(run.GenObjs.Count)} objetos ({Fmt.Num(run.GenFiles)} archivos)" : "—";
            lblComp.Text = run.CompileMains > 0 || run.CompileObjs > 0 ? $"{run.CompileMains} mains · {run.CompileObjs} dll" + (run.CompileFailed > 0 ? $" · {run.CompileFailed} fallaron" : "") : "—";
            lblWarn.Text = $"{Fmt.Num(run.Warnings)} / {run.Errors}";
            lblWarn.ForeColor = run.Errors > 0 ? Color.DarkRed : SystemColors.ControlText;
            if (mon != null)
            {
                lblCpu.Text = double.IsNaN(mon.CpuTotal) ? "n/d" : $"{mon.CpuTotal:0} %  ({Environment.ProcessorCount} núcleos)";
                lblCpuGx.Text = double.IsNaN(mon.CpuGx) ? "—" : $"{mon.CpuGx:0} %  ({mon.GxProcessCount} procesos)";
                lblCpuSql.Text = double.IsNaN(mon.CpuSql) ? "n/d" : $"{mon.CpuSql:0} %";
                lblRam.Text = double.IsNaN(mon.RamFreeMb) ? "n/d" : $"{mon.RamFreeMb / 1024:0.0} GB";
            }
            lblSlow.Text = string.Join("   ", run.SpecTimes.OrderByDescending(s => s.Secs).Take(4).Where(s => s.Secs >= 5).Select(s => $"{s.Name} {Fmt.Dur(s.Secs)}"));
        }

        void OnFinished()
        {
            mon?.StopTracking();
            UpdateProgress();
            btnCancel.Enabled = false;
            SetBusy(false);
            if (!run.Cancelled && !run.Plan.IsRepair && run.MissingTypeFiles.Count > 0 && data != null)
            {
                // Código generado viejo (CS0246): se regeneran solos esos objetos en una segunda pasada
                var rep = BuildPlan.ForRepair(run.Plan, data, run.MissingTypeFiles);
                if (rep != null)
                {
                    Status("Hubo referencias rotas en código viejo: regenero " + string.Join(", ", rep.Mains.Select(o => o.QualifiedName)) + ".");
                    Begin(rep);
                    return;
                }
            }
            if (run.TaskLoadFailed && !run.Cancelled && run.Plan.Mode == BuildMode.Mains && !run.Plan.UseBuildOne)
            {
                // Esta versión de GeneXus no aceptó la tarea de una pasada: se repite con un BuildOne de GeneXus por objeto
                var p = run.Plan;
                p.UseBuildOne = true;
                Status("La tarea de una pasada no cargó con este GeneXus: repito con un BuildOne por objeto (más lento).");
                Begin(p);
                return;
            }
            var ok = !run.Cancelled && run.ExitCode == 0 && run.Errors == 0;
            lblTitle.Text = run.Plan.Title + (run.Cancelled ? " — cancelado" : ok ? " — terminado" : " — terminado con errores");
            lblTitle.ForeColor = run.Cancelled ? Color.DimGray : ok ? Color.DarkGreen : Color.DarkRed;
            Status($"{run.Plan.Title}: {run.Phase} en {Fmt.Dur(run.Elapsed)}. Log: {run.LogFile}");
            Flash();
            System.Media.SystemSounds.Asterisk.Play();
            using (var f = new SummaryForm(run.Summary(), run.LogFile)) f.ShowDialog(this);
            var _ = LoadData();
        }

        void SetBusy(bool b)
        {
            busy = b;
            bool running = run != null && run.Running;
            bool idle = !b && !running;
            btnAnalyze.Enabled = btnOpen.Enabled = btnBrowse.Enabled = cboKb.Enabled = cboEnv.Enabled = cboGx.Enabled = btnAdd.Enabled = idle;
            btnFull.Enabled = idle;
            btnSniffOff.Enabled = btnSniffOn.Enabled = idle;
            UseWaitCursor = b && !running;
            UpdateSelectionLabel();
        }

        void Status(string s) => stLabel.Text = s;

        void OnClosingForm(object sender, FormClosingEventArgs e)
        {
            if (run != null && run.Running)
            {
                var r = MessageBox.Show(this, "Hay un build en curso. ¿Cancelarlo y salir?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) { e.Cancel = true; return; }
                run.Cancel();
            }
            mon?.Dispose();
        }

        // ------------------------------------------------------------------ optimización

        async Task RefreshDiag()
        {
            if (kb == null) return;
            var k = kb;
            txtDiag.Text = "Calculando…";
            txtDiag.Text = await Task.Run(() => Diagnose(k));
        }

        static string Diagnose(KbInfo k)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Máquina: {Environment.ProcessorCount} núcleos lógicos.");
            try
            {
                using (var ram = new PerformanceCounter("Memory", "Available MBytes"))
                    sb.AppendLine($"RAM libre: {ram.NextValue() / 1024:0.0} GB");
            }
            catch { }
            sb.AppendLine();
            try
            {
                var dt = Sql.Query(k.ConnectionString, @"
SELECT CAST(SERVERPROPERTY('Edition') AS varchar(100)) ed, CAST(SERVERPROPERTY('ProductVersion') AS varchar(30)) ver,
 (SELECT CAST(value AS int) FROM sys.database_scoped_configurations WHERE name='PARAMETER_SNIFFING') sniff,
 (SELECT is_auto_close_on FROM sys.databases WHERE database_id=DB_ID()) ac,
 (SELECT SUM(size)*8/1024 FROM sys.database_files WHERE type=0) mb", 60);
                var r = dt.Rows[0];
                sb.AppendLine($"SQL Server: {r["ed"]} {r["ver"]}   ({k.SqlServer})");
                sb.AppendLine($"Base de la KB: {k.DbName} ({r["mb"]} MB)");
                var sniff = r["sniff"] == DBNull.Value ? -1 : Convert.ToInt32(r["sniff"]);
                sb.AppendLine($"  Parameter sniffing: {(sniff == 1 ? "ON (por defecto)" : sniff == 0 ? "OFF (optimizado)" : "no disponible en esta versión")}");
                sb.AppendLine($"  AUTO_CLOSE: {(Convert.ToBoolean(r["ac"]) ? "ON" : "OFF")}");
                if (Convert.ToString(r["ed"]).StartsWith("Express"))
                    sb.AppendLine("  Express usa como máximo ~1,4 GB de memoria para datos: con KB grandes, SQL Server Developer (gratis) rinde más.");
                if (sniff == 1)
                {
                    sb.AppendLine();
                    sb.AppendLine("Recomendado: desactivar el parameter sniffing en la base de la KB.");
                    sb.AppendLine("  GeneXus busca objetos por nombre con una consulta preparada sobre EntityVersion; SQL Server compila");
                    sb.AppendLine("  el plan con la primera búsqueda (el usuario, al abrir la KB) y después recorre miles de páginas");
                    sb.AppendLine("  por cada búsqueda. Medido en una KB real: especificar 40 objetos pasó de 165-186 s a 108 s.");
                    sb.AppendLine("  No cambia datos. Se revierte con el otro botón.");
                }
            }
            catch (Exception ex) { sb.AppendLine("No pude consultar SQL Server: " + ex.Message); }

            sb.AppendLine();
            var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Artech\GeneXus\10Ev3\Environment.config");
            if (File.Exists(cfg))
            {
                var txt = File.ReadAllText(cfg);
                Func<string, string> val = key => { var m = System.Text.RegularExpressions.Regex.Match(txt, "key=\"" + key + "\" value=\"([^\"]*)\""); return m.Success ? m.Groups[1].Value : "1 (por defecto)"; };
                var spec = val("ConcurrentSpecificationInstances");
                sb.AppendLine("GeneXus (Tools > Options > Build):");
                sb.AppendLine($"  Especificación en paralelo: {spec} procesos · Generación en paralelo: {val("ConcurrentGenerationInstances")} procesos");
                int n;
                if (int.TryParse(spec, out n) && n < Environment.ProcessorCount)
                    sb.AppendLine($"  Tenés {Environment.ProcessorCount} núcleos: podés subir los procesos de especificación a {Environment.ProcessorCount}.");
                if (int.TryParse(spec, out n) && n == 1)
                    sb.AppendLine("  Con 1 proceso la especificación usa un solo núcleo: subilo en Tools > Options > Build.");
            }
            var h = RunHistory.Load(k);
            if (h.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Últimos builds con este programa:");
                foreach (var x in h.OrderByDescending(x => x.When).Take(8))
                    sb.AppendLine($"  {x.When:dd/MM HH:mm}  {x.Mode,-10} {(x.Ok ? "OK   " : "ERROR")}  {Fmt.Dur(x.TotalSecs),-12} especificados {x.SpecN}, compilados {x.CompileMainsN} mains / {x.CompileDlls} dll");
            }
            return sb.ToString();
        }

        async Task SetSniffing(bool on)
        {
            if (kb == null) return;
            var msg = on
                ? $"Volver PARAMETER_SNIFFING a su valor por defecto (ON) en la base {kb.DbName}?"
                : $"Desactivar PARAMETER_SNIFFING en la base {kb.DbName} de {kb.SqlServer}?\n\n" +
                  "Es una configuración de SQL Server para esa base: no cambia datos de la KB y se revierte con el otro botón.";
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var k = kb;
            try
            {
                await Task.Run(() => Sql.Exec(k.ConnectionString,
                    $"ALTER DATABASE SCOPED CONFIGURATION SET PARAMETER_SNIFFING = {(on ? "ON" : "OFF")}; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;"));
                Status(on ? "Parameter sniffing vuelto a ON." : "Parameter sniffing desactivado en la base de la KB.");
            }
            catch (Exception ex) { MessageBox.Show(this, "No se pudo aplicar (¿permisos sobre la base?):\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            await RefreshDiag();
            await RefreshInfo();
        }

        // ------------------------------------------------------------------ aviso en la barra de tareas

        [StructLayout(LayoutKind.Sequential)]
        struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
        [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        void Flash()
        {
            try
            {
                var fi = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf(typeof(FLASHWINFO)), hwnd = Handle, dwFlags = 3 | 12, uCount = 5, dwTimeout = 0 };
                FlashWindowEx(ref fi);
            }
            catch { }
        }
    }

    class SummaryForm : Form
    {
        public SummaryForm(string text, string logFile)
        {
            Text = "Resultado del build";
            Size = new Size(820, 560);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9f);
            var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9.5f), Text = text.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n") };
            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft };
            var close = new Button { Text = "Cerrar", AutoSize = true, Height = 30, DialogResult = DialogResult.OK };
            var open = new Button { Text = "Abrir log completo", AutoSize = true, Height = 30 };
            var copy = new Button { Text = "Copiar", AutoSize = true, Height = 30 };
            open.Click += (s, e) => { if (File.Exists(logFile)) Process.Start("notepad.exe", "\"" + logFile + "\""); };
            copy.Click += (s, e) => { try { Clipboard.SetText(box.Text); } catch { } };
            btns.Controls.AddRange(new Control[] { close, open, copy });
            Controls.Add(box);
            Controls.Add(btns);
            AcceptButton = close;
        }
    }
}
