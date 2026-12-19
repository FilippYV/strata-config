// Launch card editor (embedded in the "Launch" tab of the main window): tune a
// model's `strata launch` parameters, save them into router.json (the source of
// truth), launch them without saving, and round-trip them with .bat cards.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace StrataManager
{
  // the whole editor as a control, so it can live in a tab or in a dialog form
  internal sealed class LaunchEditorPanel : UserControl
  {
    private static readonly Color Bg = Color.FromArgb(18, 18, 26);
    private static readonly Color Card = Color.FromArgb(27, 27, 36);
    private static readonly Color Border = Color.FromArgb(42, 42, 54);
    private static readonly Color Fg = Color.FromArgb(232, 234, 242);
    private static readonly Color Muted = Color.FromArgb(138, 143, 163);
    private static readonly Color Accent = Color.FromArgb(46, 204, 113);
    private static readonly Color Err = Color.FromArgb(228, 101, 90);

    private const string NewItem = "(new model)";

    private readonly Manager mgr;
    private readonly ListBox lbModels = new ListBox();
    private readonly TextBox tbName = Box();
    private readonly TextBox tbPreset = Box();
    private readonly TextBox tbFamily = Box();
    private readonly TextBox tbModel = Box();
    private readonly TextBox tbModelPath = Box();
    private readonly TextBox tbDataDir = Box();
    private readonly TextBox tbContext = Box();
    private readonly ComboBox cmbKv = Combo("int8", "q4_0", "k8v4", "fp16");
    private readonly ComboBox cmbVision = Combo("off", "on", "gpu", "cpu");
    private readonly ComboBox cmbDrafting = Combo("auto", "mtp", "dflash2", "off");
    private readonly ComboBox cmbRoles = Combo("1=main,0=helper", "0=main,1=helper", "1", "0", "off");
    private readonly TextBox tbGpuList = Box();
    private readonly TextBox tbLayerSplit = Box();
    private readonly TextBox tbReserve = Box();
    private readonly TextBox tbReserveLater = Box();
    private readonly TextBox tbBudget = Box();
    private readonly TextBox tbExtra = new TextBox();
    private readonly TextBox tbAccess = Box();
    private readonly TextBox tbPort = Box();
    private readonly TextBox tbKeyEnv = Box();
    private readonly TextBox tbLog = new TextBox();
    private readonly Label status = new Label();

    private string currentId = "";
    private bool loading;
    private LaunchSpec current = new LaunchSpec();
    // set by "Duplicate model": the copied card keeps the source's canonical id
    // and joins the source's group when Save + apply registers it as a new model
    private Spec copySource = null;
    private string copyGroup = "";

    public LaunchEditorPanel(Manager m)
    {
      mgr = m;
      BackColor = Bg;
      ForeColor = Fg;
      Font = new Font("Segoe UI", 8.5f);

      Panel left = new Panel();
      left.Dock = DockStyle.Left;
      left.Width = 260;
      left.BackColor = Bg;
      left.Padding = new Padding(8, 8, 4, 8);
      Label lModels = new Label();
      lModels.Text = "Models (router.json)";
      lModels.Dock = DockStyle.Top;
      lModels.Height = 20;
      lModels.ForeColor = Muted;
      lbModels.Dock = DockStyle.Fill;
      lbModels.BackColor = Card;
      lbModels.ForeColor = Fg;
      lbModels.BorderStyle = BorderStyle.FixedSingle;
      lbModels.IntegralHeight = false;
      lbModels.SelectedIndexChanged += delegate(object s, EventArgs e) { if (!loading) LoadModel(); };
      Button bDup = Btn("Duplicate model", 240, Fg, delegate { DoDuplicate(); });
      bDup.Dock = DockStyle.Bottom;
      bDup.Height = 28;
      left.Controls.Add(lbModels);
      left.Controls.Add(bDup);
      left.Controls.Add(lModels);

      Panel right = new Panel();
      right.Dock = DockStyle.Fill;
      right.AutoScroll = true;
      right.BackColor = Bg;
      right.Padding = new Padding(6, 4, 6, 4);
      right.Controls.Add(BuildForm());

      Panel bottom = new Panel();
      bottom.Dock = DockStyle.Bottom;
      bottom.Height = 210;
      bottom.BackColor = Bg;
      bottom.Padding = new Padding(8, 2, 8, 6);

      FlowLayoutPanel buttons = new FlowLayoutPanel();
      buttons.Dock = DockStyle.Top;
      buttons.Height = 38;
      buttons.WrapContents = false;
      buttons.BackColor = Bg;
      buttons.Controls.Add(Btn("Launch (custom)", 120, Accent, delegate { DoLaunchCustom(); }));
      buttons.Controls.Add(Btn("Plan (--plan)", 110, Fg, delegate { DoPlan(); }));
      buttons.Controls.Add(Btn("Save + apply", 110, Fg, delegate { DoSave(); }));
      buttons.Controls.Add(Btn("Restart model", 110, Fg, delegate { DoRestart(); }));
      buttons.Controls.Add(Btn("Load .bat…", 100, Fg, delegate { DoImport(); }));
      buttons.Controls.Add(Btn("Import all .bat", 110, Accent, delegate { DoImportAll(); }));
      buttons.Controls.Add(Btn("Export .bat…", 110, Fg, delegate { DoExport(); }));
      buttons.Controls.Add(Btn("Delete model", 100, Err, delegate { DoDelete(); }));
      buttons.Controls.Add(Btn("Reload files", 100, Fg, delegate { DoReload(); }));

      tbLog.Dock = DockStyle.Fill;
      tbLog.Multiline = true;
      tbLog.ReadOnly = true;
      tbLog.ScrollBars = ScrollBars.Both;
      tbLog.WordWrap = false;
      tbLog.BackColor = Color.FromArgb(12, 12, 18);
      tbLog.ForeColor = Muted;
      tbLog.Font = new Font("Consolas", 8.5f);
      tbLog.BorderStyle = BorderStyle.FixedSingle;

      status.Dock = DockStyle.Bottom;
      status.Height = 20;
      status.ForeColor = Muted;
      status.TextAlign = ContentAlignment.MiddleLeft;

      bottom.Controls.Add(tbLog);
      bottom.Controls.Add(buttons);
      bottom.Controls.Add(status);

      Controls.Add(right);
      Controls.Add(left);
      Controls.Add(bottom);

      PreviewKeyDown += delegate(object s, PreviewKeyDownEventArgs e) {
        if (e.KeyCode == Keys.Escape) e.IsInputKey = true;
      };
      KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape && ParentForm != null) ParentForm.Close(); };
      ReloadModels();
    }

    // ---------- widgets ------------------------------------------------------

    private static TextBox Box()
    {
      TextBox t = new TextBox();
      t.BackColor = Card;
      t.ForeColor = Fg;
      t.BorderStyle = BorderStyle.FixedSingle;
      return t;
    }

    private static ComboBox Combo(params string[] items)
    {
      ComboBox c = new ComboBox();
      c.DropDownStyle = ComboBoxStyle.DropDown;
      c.BackColor = Card;
      c.ForeColor = Fg;
      c.FlatStyle = FlatStyle.Flat;
      foreach (string s in items) c.Items.Add(s);
      return c;
    }

    private static Button Btn(string text, int width, Color fore, EventHandler onClick)
    {
      Button b = new Button();
      b.Text = text;
      b.Width = width;
      b.Height = 28;
      b.FlatStyle = FlatStyle.Flat;
      b.FlatAppearance.BorderColor = Border;
      b.BackColor = Color.FromArgb(34, 34, 46);
      b.ForeColor = fore;
      b.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 46, 62);
      b.Click += onClick;
      return b;
    }

    private Control BuildForm()
    {
      TableLayoutPanel g = new TableLayoutPanel();
      g.Dock = DockStyle.Top;
      g.AutoSize = true;
      g.ColumnCount = 2;
      g.Padding = new Padding(4, 4, 4, 4);
      g.BackColor = Bg;
      g.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
      g.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 520));

      Row(g, "name", tbName);
      Row(g, "preset (--save-preset)", tbPreset);
      Row(g, "family", tbFamily);
      Row(g, "model", tbModel);
      Row(g, "model path (optional)", tbModelPath);
      Row(g, "data dir", tbDataDir);
      Row(g, "context (64k, 144k, …)", tbContext);
      Row(g, "kv format", cmbKv);
      Row(g, "vision", cmbVision);
      Row(g, "drafting", cmbDrafting);
      Row(g, "gpu roles", cmbRoles);
      Row(g, "gpu list (optional)", tbGpuList);
      Row(g, "--set layer_split", tbLayerSplit);
      Row(g, "--set vram-reserve-mib", tbReserve);
      Row(g, "--set vram-reserve-later-mib", tbReserveLater);
      Row(g, "--set resident-budget-gib", tbBudget);
      Row(g, "access (card only)", tbAccess);
      Row(g, "port (card only)", tbPort);
      Row(g, "api key env", tbKeyEnv);

      Label extraLabel = new Label();
      extraLabel.Text = "extra args / --set key=value lines\n(one per line, preserved verbatim)";
      extraLabel.ForeColor = Muted;
      extraLabel.Dock = DockStyle.Fill;
      extraLabel.TextAlign = ContentAlignment.TopLeft;
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
      g.Controls.Add(extraLabel, 0, g.RowCount);
      tbExtra.Multiline = true;
      tbExtra.ScrollBars = ScrollBars.Vertical;
      tbExtra.BackColor = Card;
      tbExtra.ForeColor = Fg;
      tbExtra.BorderStyle = BorderStyle.FixedSingle;
      tbExtra.Dock = DockStyle.Fill;
      g.Controls.Add(tbExtra, 1, g.RowCount);
      g.RowCount++;

      Label note = new Label();
      note.Text = "\"Launch (custom)\" starts the engine with these parameters without saving.\n" +
                  "\"Save + apply\" writes them into router.json (\"(new model)\" adds a new one).\n" +
                  "\"Duplicate model\" copies the selected card into a new model (new preset slug).\n" +
                  "The manager always overrides --port/--access; each card keeps its own --save-preset.\n" +
                  "gpu list: a slot number (0/1) or a card name (V100, 1080 Ti) resolved via nvidia-smi.";
      note.ForeColor = Muted;
      note.Dock = DockStyle.Fill;
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
      g.Controls.Add(note, 0, g.RowCount);
      g.SetColumnSpan(note, 2);
      g.RowCount++;
      return g;
    }

    private static void Row(TableLayoutPanel g, string label, Control c)
    {
      Label l = new Label();
      l.Text = label;
      l.ForeColor = Muted;
      l.Dock = DockStyle.Fill;
      l.TextAlign = ContentAlignment.MiddleLeft;
      c.Dock = DockStyle.Fill;
      int r = g.RowCount;
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
      g.Controls.Add(l, 0, r);
      g.Controls.Add(c, 1, r);
      g.RowCount++;
    }

    private void Status(string text, bool bad)
    {
      status.Text = text;
      status.ForeColor = bad ? Err : (text.Length > 0 ? Accent : Muted);
    }

    // ---------- model list ---------------------------------------------------

    private void ReloadModels()
    {
      string keep = currentId;
      loading = true;
      lbModels.Items.Clear();
      lbModels.Items.Add(NewItem);
      foreach (Spec s in mgr.Specs) lbModels.Items.Add(new ModelItem(s));
      loading = false;
      int idx = -1;
      for (int i = 0; i < lbModels.Items.Count; i++) {
        ModelItem it = lbModels.Items[i] as ModelItem;
        if (it != null && it.Spec.Id == keep) idx = i;
      }
      if (idx < 0) idx = 0;
      lbModels.SelectedIndex = idx;
    }

    private sealed class ModelItem
    {
      public readonly Spec Spec;
      public ModelItem(Spec s) { Spec = s; }
      public override string ToString()
      {
        return Spec.Name + "  [" + Spec.Preset + "]";
      }
    }

    private Spec Selected()
    {
      ModelItem it = lbModels.SelectedItem as ModelItem;
      return it != null ? it.Spec : null;
    }

    private void LoadModel()
    {
      copySource = null;
      copyGroup = "";
      if (lbModels.SelectedIndex == 0) { LoadNewModel(); return; }
      Spec s = Selected();
      if (s == null) return;
      currentId = s.Id;
      current = LaunchSpec.FromArgs(s.Launch);
      if (current.Preset.Length == 0) current.Preset = s.Preset;
      if (s.Launch == null || s.Launch.Count == 0) {
        string bat = LaunchSpec.FindBat(mgr.Cfg.WorkDir, s.Preset);
        if (bat != null) {
          try {
            current = LaunchSpec.LoadBat(bat);
            tbLog.Text = "imported defaults from " + bat;
          } catch (Exception e) { tbLog.Text = "import failed: " + e.Message; }
        } else {
          tbLog.Text = "no launch list and no matching .bat card; start from the preset fields";
        }
      }
      Fill(current);
      Status("", false);
    }

    private void LoadNewModel()
    {
      currentId = "";
      current = new LaunchSpec();
      Fill(current);
      Status("new model: fill the fields and press \"Save + apply\"", false);
    }

    private void Fill(LaunchSpec c)
    {
      tbName.Text = Selected() != null ? Selected().Name : "";
      tbPreset.Text = c.Preset;
      tbFamily.Text = c.Family;
      tbModel.Text = c.Model;
      tbModelPath.Text = c.ModelPath;
      tbDataDir.Text = c.DataDir;
      tbContext.Text = c.Context;
      cmbKv.Text = c.Kv;
      cmbVision.Text = c.Vision;
      cmbDrafting.Text = c.Drafting;
      cmbRoles.Text = c.GpuRoles;
      tbGpuList.Text = c.GpuList;
      tbLayerSplit.Text = c.Set("layer_split");
      if (tbLayerSplit.Text.Length == 0) tbLayerSplit.Text = c.Set("layer-split");
      tbReserve.Text = c.Set("vram-reserve-mib");
      tbReserveLater.Text = c.Set("vram-reserve-later-mib");
      tbBudget.Text = c.Set("resident-budget-gib");
      tbAccess.Text = c.Access;
      tbPort.Text = c.Port;
      tbKeyEnv.Text = c.ApiKeyEnv;

      StringBuilder ex = new StringBuilder();
      foreach (string[] kv in c.Sets) {
        string k = kv[0];
        if (Same(k, "layer_split") || Same(k, "layer-split") || Same(k, "vram-reserve-mib") ||
            Same(k, "vram-reserve-later-mib") || Same(k, "resident-budget-gib")) continue;
        ex.Append(k).Append('=').Append(kv[1]).Append("\r\n");
      }
      foreach (string e in c.Extras) ex.Append(LaunchSpec.Quote(e)).Append(' ');
      tbExtra.Text = ex.ToString().TrimEnd();
    }

    private static bool Same(string a, string b)
    {
      return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private LaunchSpec Collect()
    {
      LaunchSpec c = new LaunchSpec();
      c.BatPath = current.BatPath;
      c.Comment = current.Comment;
      c.Preset = tbPreset.Text.Trim();
      c.Family = tbFamily.Text.Trim();
      c.Model = tbModel.Text.Trim();
      c.ModelPath = tbModelPath.Text.Trim();
      c.DataDir = tbDataDir.Text.Trim();
      c.Context = tbContext.Text.Trim();
      c.Kv = cmbKv.Text.Trim();
      c.Vision = cmbVision.Text.Trim();
      c.Drafting = cmbDrafting.Text.Trim();
      c.GpuRoles = cmbRoles.Text.Trim();
      c.GpuList = tbGpuList.Text.Trim();
      c.Access = tbAccess.Text.Trim();
      c.Port = tbPort.Text.Trim();
      c.ApiKeyEnv = tbKeyEnv.Text.Trim();
      SetOrDrop(c, "layer_split", tbLayerSplit.Text);
      SetOrDrop(c, "vram-reserve-mib", tbReserve.Text);
      SetOrDrop(c, "vram-reserve-later-mib", tbReserveLater.Text);
      SetOrDrop(c, "resident-budget-gib", tbBudget.Text);

      foreach (string raw in tbExtra.Text.Replace("\r\n", "\n").Split('\n')) {
        string line = raw.Trim();
        if (line.Length == 0) continue;
        if (!line.StartsWith("--") && line.IndexOf('=') > 0 && line.IndexOf(' ') < 0) {
          int j = line.IndexOf('=');
          c.Sets.Add(new string[] { line.Substring(0, j), line.Substring(j + 1) });
        } else {
          foreach (string t in LaunchSpec.Tokenize(line)) c.Extras.Add(t);
        }
      }
      return c;
    }

    private static void SetOrDrop(LaunchSpec c, string key, string value)
    {
      value = value.Trim();
      if (value.Length == 0) return;
      int n;
      if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return;
      c.Sets.Add(new string[] { key, value });
    }

    private static int ContextTokens(string s)
    {
      s = (s ?? "").Trim().ToLowerInvariant();
      if (s.Length == 0) return 0;
      int mul = 1;
      if (s.EndsWith("k")) { mul = 1024; s = s.Substring(0, s.Length - 1); }
      else if (s.EndsWith("m")) { mul = 1024 * 1024; s = s.Substring(0, s.Length - 1); }
      int n;
      if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return 0;
      return n * mul;
    }

    // ---------- actions ------------------------------------------------------

    private string UniquePresetSlug(string candidate)
    {
      string c = candidate; int n = 2;
      while (true) {
        bool taken = false;
        foreach (Spec s in mgr.Specs)
          if (string.Equals(s.Preset, c, StringComparison.OrdinalIgnoreCase)) { taken = true; break; }
        if (!taken) return c;
        c = candidate + n++;
      }
    }

    // copies the selected model's whole launch card into the "(new model)" view;
    // nothing is written until Save + apply, and the source stays untouched
    private void DoDuplicate()
    {
      Spec s = Selected();
      if (s == null || lbModels.SelectedIndex == 0) { Status("select a model to duplicate", true); return; }
      LaunchSpec c = LaunchSpec.FromArgs(s.Launch);
      string baseSlug = s.Preset.Length > 0 ? s.Preset : (c.Preset.Length > 0 ? c.Preset : s.Id);
      c.Preset = UniquePresetSlug(baseSlug + "-copy");
      loading = true;
      lbModels.SelectedIndex = 0;
      loading = false;
      currentId = "";
      current = c;
      copySource = s;
      copyGroup = "";
      foreach (Group g in mgr.Groups) {
        foreach (Spec it in g.Items) if (it.Id == s.Id) { copyGroup = g.Name; break; }
        if (copyGroup.Length > 0) break;
      }
      Fill(c);
      tbName.Text = s.Name + " (copy)";
      tbLog.Text = "copy of " + s.Id + ": check the fields, then Save + apply adds a new model\r\n" +
                   "new preset slug: " + c.Preset + "\r\n" +
                   "launch line:\r\nstrata " + mgr.Eng.BuildArgs(SpecOf(c), false);
      Status("copy of " + s.Id + " ready: press Save + apply to add the new model", false);
    }

    private void DoLaunchCustom()
    {
      LaunchSpec c = Collect();
      if (c.Family.Length == 0 || c.Model.Length == 0) { Status("family and model are required", true); return; }
      mgr.RequestCustom(c);
      Status("custom launch requested " + (c.Preset.Length > 0 ? c.Preset : "(unnamed)") + " — nothing saved", false);
      tbLog.Text = "launch line:\r\nstrata " + mgr.Eng.BuildArgs(SpecOf(c), false);
    }

    // a throwaway spec so BuildArgs can quote the collected card
    private static Spec SpecOf(LaunchSpec c)
    {
      Spec s = new Spec();
      s.Id = "custom";
      s.Preset = c.Preset;
      s.Canonical = "custom";
      s.Launch = c.ToArgs();
      return s;
    }

    private void DoPlan()
    {
      LaunchSpec c = Collect();
      Spec baseSpec = Selected();
      Spec probe = SpecOf(c);
      probe.Id = baseSpec != null ? baseSpec.Id : "custom";
      probe.Canonical = baseSpec != null ? baseSpec.Canonical : "custom";
      Status("planning…", false);
      tbLog.Text = "running: " + mgr.Eng.BuildArgs(probe, true);
      Thread t = new Thread(delegate() {
        OpResult r = mgr.Eng.Plan(probe);
        string text = "exit " + (r.Ok ? "0" : "non-zero") + " in " + r.Seconds + "s\r\n" + r.Message;
        BeginInvoke((Action)delegate {
          tbLog.Text = PrettyJson(text);
          Status(r.Ok ? "plan ok" : "plan failed", !r.Ok);
        });
      });
      t.IsBackground = true;
      t.Start();
    }

    private void DoSave()
    {
      LaunchSpec c = Collect();
      if (c.Family.Length == 0 || c.Model.Length == 0) { Status("family and model are required", true); return; }
      if (c.Preset.Length == 0) { Status("preset is required (--save-preset)", true); return; }
      if (c.GpuRoles.Length == 0 && c.GpuList.Length == 0) Status("no gpu roles: the engine will choose", false);
      int ctx = ContextTokens(c.Context);
      string displayName = tbName.Text.Trim().Length > 0 ? tbName.Text.Trim() : c.Preset;

      // "(new model)" is selected: register a fresh model instead of editing
      if (lbModels.SelectedIndex == 0) {
        Spec n = new Spec();
        string id = c.Preset.ToLowerInvariant();
        if (copySource != null && copySource.Id.Length > 0) {
          string baseId = copySource.Id + "-copy"; int k = 2;
          id = baseId;
          while (mgr.Find(id) != null) id = baseId + k++;
          n.Id = id;
        } else {
          n.Id = mgr.Find(id) != null ? "bat-" + id : id;
        }
        n.Preset = c.Preset;
        n.Canonical = copySource != null && copySource.Canonical.Length > 0 ? copySource.Canonical : Manager.CanonicalFor(c.Model);
        if (n.Canonical.Length == 0) n.Canonical = copySource != null ? copySource.Canonical : c.Model;
        n.Name = displayName;
        n.Context = ctx;
        n.Image = c.Vision.Length > 0 && !string.Equals(c.Vision, "off", StringComparison.OrdinalIgnoreCase);
        n.Launch = c.ToArgs();
        string targetGroup = copyGroup.Length > 0 ? copyGroup : "Cards";
        string addErr = mgr.AddModel(n, targetGroup);
        if (addErr.Length > 0) { Status(addErr, true); return; }
        copySource = null;
        copyGroup = "";
        current = c;
        currentId = n.Id;
        ReloadModels();
        Status("added " + n.Id + " to router.json and the \"" + targetGroup + "\" group", false);
        tbLog.Text = "launch line:\r\nstrata " + mgr.Eng.BuildArgs(n, false);
        return;
      }

      Spec s = Selected();
      if (s == null) { Status("select an existing model to save into", true); return; }
      string err = mgr.SaveModelLaunch(s.Id, c.ToArgs(), displayName, ctx);
      if (err.Length > 0) { Status(err, true); return; }
      current = c;
      ReloadModels();
      Status("saved to router.json" + (mgr.LoadedPreset == s.Preset ? " — press Restart model to apply" : ""), false);
      tbLog.Text = "launch line:\r\nstrata " + mgr.Eng.BuildArgs(s, false);
    }

    private void DoRestart()
    {
      Spec s = Selected();
      if (s == null) return;
      mgr.RestartModel(s.Id);
      Status("requested " + s.Preset + " (watch the swap log)", false);
    }

    private void DoImport()
    {
      using (OpenFileDialog d = new OpenFileDialog()) {
        d.Title = "Import a launch card";
        d.Filter = "Batch cards (*.bat)|*.bat|All files (*.*)|*.*";
        string dir = Path.Combine(mgr.Cfg.WorkDir, "good");
        if (Directory.Exists(dir)) d.InitialDirectory = dir;
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try {
          LaunchSpec c = LaunchSpec.LoadBat(d.FileName);
          current = c;
          if (c.Preset.Length == 0 && Selected() != null) c.Preset = Selected().Preset;
          Fill(c);
          Status("imported " + Path.GetFileName(d.FileName) + " — press Save + apply", false);
        } catch (Exception e) {
          Status("import failed: " + e.Message, true);
        }
      }
    }

    private void DoImportAll()
    {
      Status("scanning good\\ and good_uncensured\\…", false);
      Thread t = new Thread(delegate() {
        List<string> added = mgr.ImportBatCards();
        BeginInvoke((Action)delegate {
          ReloadModels();
          Status(added.Count > 0 ? "imported " + added.Count + " card(s) into the \"Cards\" group"
                                 : "nothing new: every card is already in router.json", added.Count == 0);
          tbLog.Text = added.Count > 0 ? "added model ids:\r\n" + string.Join("\r\n", added.ToArray()) : "";
        });
      });
      t.IsBackground = true;
      t.Start();
    }

    private void DoDelete()
    {
      Spec s = Selected();
      if (s == null || lbModels.SelectedIndex == 0) return;
      DialogResult ok = MessageBox.Show(this, "Delete model \"" + s.Id + "\" from router.json?",
        "Delete model", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
      if (ok != DialogResult.Yes) return;
      string err = mgr.DeleteModel(s.Id);
      if (err.Length > 0) { Status(err, true); return; }
      currentId = "";
      ReloadModels();
      Status("deleted " + s.Id, false);
    }

    private void DoExport()
    {
      LaunchSpec c = Collect();
      string start = c.BatPath;
      if (string.IsNullOrEmpty(start)) {
        Spec s = Selected();
        if (s != null) {
          string found = LaunchSpec.FindBat(mgr.Cfg.WorkDir, s.Preset);
          if (!string.IsNullOrEmpty(found)) start = found;
        }
        if (string.IsNullOrEmpty(start))
          start = Path.Combine(mgr.Cfg.WorkDir, "good_uncensured", "launch-" +
            (c.Preset.Length > 0 ? c.Preset : "custom") + ".bat");
      }
      using (SaveFileDialog d = new SaveFileDialog()) {
        d.Title = "Export the launch card";
        d.Filter = "Batch cards (*.bat)|*.bat";
        d.FileName = start;
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try {
          LaunchSpec.SaveBat(d.FileName, c);
          current.BatPath = d.FileName;
          Status("exported " + Path.GetFileName(d.FileName) + " (previous file kept as .bak)", false);
          tbLog.Text = "wrote: " + d.FileName;
        } catch (Exception e) {
          Status("export failed: " + e.Message, true);
        }
      }
    }

    private void DoReload()
    {
      string err = mgr.ReloadFromDisk();
      if (err.Length > 0) { Status(err, true); return; }
      ReloadModels();
      Status("reloaded router.json + groups.json", false);
    }

    // crude pretty-printer: puts one key per line so a long plan stays readable
    private static string PrettyJson(string text)
    {
      StringBuilder sb = new StringBuilder();
      bool q = false;
      foreach (char ch in text) {
        if (ch == '"') q = !q;
        sb.Append(ch);
        if (!q && (ch == ',' || ch == '{')) sb.Append("\r\n");
      }
      return sb.ToString();
    }
  }

  // dialog wrapper for the panel (kept for the "Launch params" button)
  internal sealed class LaunchEditorForm : Form
  {
    public LaunchEditorForm(Manager m)
    {
      Text = "Strata Manager — launch parameters";
      BackColor = Color.FromArgb(18, 18, 26);
      ForeColor = Color.FromArgb(232, 234, 242);
      Size = new Size(1060, 760);
      MinimumSize = new Size(880, 620);
      StartPosition = FormStartPosition.CenterParent;
      Controls.Add(new LaunchEditorPanel(m));
    }
  }
}
