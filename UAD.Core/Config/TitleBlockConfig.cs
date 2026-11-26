using System;
using System.IO;
using System.Text;

namespace UAD.Core.Config
{
    /// <summary>
    /// Title-block strings that appear in the C10 reference sheet.
    /// Load from JSON config file at runtime so they can be changed without recompiling.
    /// Falls back to built-in defaults when the file is missing or malformed.
    /// </summary>
    public class TitleBlockConfig
    {
        // ── Fields read from config ───────────────────────────────────────────────
        public string Company          { get; set; } = "CANON";
        public string Checker          { get; set; } = "CVN NGUYEN THIEN TUONG";
        public string CheckerBadge     { get; set; } = "6609-1411";
        public string Approver1st      { get; set; } = "CVN DANG XUAN QUYET";
        public string Approver1stDate  { get; set; } = "2024/12/13";
        public string Designer         { get; set; } = "CVN NONG THANH HUY";
        public string DesignerBadge    { get; set; } = "6609-8836";
        public string DefaultPartsNo   { get; set; } = "QI9-1687-C10";
        public string DefaultMaterial  { get; set; } = "SUS303";

        // ── Singleton load ────────────────────────────────────────────────────────
        private static TitleBlockConfig _instance;
        private static readonly object  _lock = new object();

        public static TitleBlockConfig Current
        {
            get
            {
                if (_instance != null) return _instance;
                lock (_lock)
                {
                    if (_instance == null) _instance = Load();
                    return _instance;
                }
            }
        }

        /// <summary>Force reload from disk (call after editing the config file).</summary>
        public static void Reload() { lock (_lock) { _instance = Load(); } }

        // ── Serialization (minimal JSON — no external library needed) ─────────────
        private static TitleBlockConfig Load()
        {
            var cfg = new TitleBlockConfig();
            string path = ConfigFilePath();
            if (!File.Exists(path))
            {
                // Write defaults so user can find and edit the file.
                Save(cfg, path);
                return cfg;
            }
            try
            {
                // Very simple key:value JSON parser — avoids taking a NuGet dependency.
                string json = File.ReadAllText(path, Encoding.UTF8);
                SetField(cfg, json, "Company",         v => cfg.Company         = v);
                SetField(cfg, json, "Checker",         v => cfg.Checker         = v);
                SetField(cfg, json, "CheckerBadge",    v => cfg.CheckerBadge    = v);
                SetField(cfg, json, "Approver1st",     v => cfg.Approver1st     = v);
                SetField(cfg, json, "Approver1stDate", v => cfg.Approver1stDate = v);
                SetField(cfg, json, "Designer",        v => cfg.Designer        = v);
                SetField(cfg, json, "DesignerBadge",   v => cfg.DesignerBadge   = v);
                SetField(cfg, json, "DefaultPartsNo",  v => cfg.DefaultPartsNo  = v);
                SetField(cfg, json, "DefaultMaterial", v => cfg.DefaultMaterial  = v);
            }
            catch { /* use defaults on parse error */ }
            return cfg;
        }

        private static void SetField(TitleBlockConfig cfg, string json, string key, Action<string> setter)
        {
            // Matches: "Key": "Value"
            string pattern = "\"" + key + "\"";
            int idx = json.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return;
            int colon = json.IndexOf(':', idx + pattern.Length);
            if (colon < 0) return;
            int q1 = json.IndexOf('"', colon + 1);
            if (q1 < 0) return;
            int q2 = json.IndexOf('"', q1 + 1);
            if (q2 < 0) return;
            setter(json.Substring(q1 + 1, q2 - q1 - 1));
        }

        private static void Save(TitleBlockConfig cfg, string path)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("{");
                AppendJsonField(sb, "Company",         cfg.Company,        last: false);
                AppendJsonField(sb, "Checker",         cfg.Checker,        last: false);
                AppendJsonField(sb, "CheckerBadge",    cfg.CheckerBadge,   last: false);
                AppendJsonField(sb, "Approver1st",     cfg.Approver1st,    last: false);
                AppendJsonField(sb, "Approver1stDate", cfg.Approver1stDate,last: false);
                AppendJsonField(sb, "Designer",        cfg.Designer,       last: false);
                AppendJsonField(sb, "DesignerBadge",   cfg.DesignerBadge,  last: false);
                AppendJsonField(sb, "DefaultPartsNo",  cfg.DefaultPartsNo, last: false);
                AppendJsonField(sb, "DefaultMaterial", cfg.DefaultMaterial,last: true);
                sb.AppendLine("}");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { /* ignore write errors */ }
        }

        private static void AppendJsonField(StringBuilder sb, string key, string value, bool last)
        {
            sb.Append("  \"").Append(key).Append("\": \"").Append(value).Append("\"");
            if (!last) sb.Append(",");
            sb.AppendLine();
        }

        private static string ConfigFilePath()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "UniversalAutoDrawing");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "titleblock.json");
        }
    }
}
