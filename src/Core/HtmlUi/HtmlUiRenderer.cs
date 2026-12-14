using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DisplayKit.Elements;
using DisplayKit.Enums;
using HintChorus.Core.Diagnostics;
using LabApi.Features.Console;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Paths;
using Logger = LabApi.Features.Console.Logger;
using UnityEngine;
using UnityEngine.UIElements;

namespace HintChorus.Core.HtmlUi
{
    /// <summary>
    /// 指定插件的 HTML + CSS 模板显示：读取 sailfar-ui-overrides.json 中登记的
    /// 插件 → 模板映射，把插件产生的 Hint 文本套进 HTML/CSS 模板，转换为游戏内
    /// DisplayKit 元素 UI（每玩家独立画布）。
    /// </summary>
    internal sealed class HtmlUiRenderer
    {
        private sealed class Binding
        {
            public string Plugin = string.Empty;
            public string TemplateId = string.Empty;
            public string HtmlPath = string.Empty;
            public string CssPath = string.Empty;
        }

        private sealed class CanvasEntry
        {
            public DisplayCanvas Canvas;
            public HtmlView View;
            public string TemplateId = string.Empty;
            public string LastKey = string.Empty;
            public int Seq;
        }

        private readonly List<Binding> _bindings = new List<Binding>();
        private readonly Dictionary<string, HtmlDocument> _docCache = new Dictionary<string, HtmlDocument>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ReferenceHub, Dictionary<string, CanvasEntry>> _canvases = new Dictionary<ReferenceHub, Dictionary<string, CanvasEntry>>();
        private bool _loaded;
        private DateTime _overrideMtime;
        private DateTime _lastCheckUtc;
        private string _configDir = string.Empty;
        private string _templateDir = string.Empty;

        public bool HasBindings
        {
            get
            {
                EnsureLoaded();
                return _bindings.Count > 0;
            }
        }

        public bool IsRouted(string owner)
        {
            EnsureLoaded();
            return FindBinding(owner) != null;
        }

        private void EnsureLoaded()
        {
            try
            {
                DateTime utcNow = DateTime.UtcNow;
                if (_loaded && (utcNow - _lastCheckUtc).TotalSeconds < 1.5) return;
                _lastCheckUtc = utcNow;
                string cfgRoot = PathManager.Configs.FullName;
                string port = Server.Port.ToString();
                _configDir = Path.Combine(cfgRoot, port, "HintChorus");
                _templateDir = Path.Combine(_configDir, "templates");
                string overrides = Path.Combine(_configDir, "sailfar-ui-overrides.json");
                DateTime mtime = File.Exists(overrides) ? File.GetLastWriteTimeUtc(overrides) : DateTime.MinValue;
                if (_loaded && mtime == _overrideMtime) return;
                _loaded = true;
                _overrideMtime = mtime;
                _bindings.Clear();
                _docCache.Clear();
                if (!File.Exists(overrides) || !Directory.Exists(_templateDir)) return;
                string json = File.ReadAllText(overrides, Encoding.UTF8);
                foreach (Match m in Regex.Matches(json, "\\{[^{}]*\\}", RegexOptions.Singleline))
                {
                    string block = m.Value;
                    string plugin = Extract(json: block, key: "plugin");
                    string template = Extract(json: block, key: "template");
                    if (plugin.Length == 0 || template.Length == 0) continue;
                    if (_bindings.Any(b => string.Equals(b.Plugin, plugin, StringComparison.OrdinalIgnoreCase))) continue;
                    string html = Path.Combine(_templateDir, template + ".html");
                    if (!File.Exists(html)) continue;
                    string css = Path.Combine(_templateDir, template + ".css");
                    _bindings.Add(new Binding
                    {
                        Plugin = plugin,
                        TemplateId = template,
                        HtmlPath = html,
                        CssPath = File.Exists(css) ? css : string.Empty
                    });
                }
                // 自动转译插件映射表（PluginTranspiler 生成，保证范围内插件即使没有手写 overrides 也纳入 HTML UI）
                string autoMap = Path.Combine(_templateDir, "auto-map.json");
                if (File.Exists(autoMap))
                {
                    string mapJson = File.ReadAllText(autoMap, Encoding.UTF8);
                    foreach (Match m in Regex.Matches(mapJson, "\"((?:\\\\.|[^\"\\\\])*)\"\\s*:\\s*\"([^\"]+)\""))
                    {
                        string plugin = m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
                        string template = m.Groups[2].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
                        if (plugin.Length == 0 || template.Length == 0) continue;
                        if (_bindings.Any(b => string.Equals(b.Plugin, plugin, StringComparison.OrdinalIgnoreCase))) continue;
                        string html = Path.Combine(_templateDir, template + ".html");
                        if (!File.Exists(html)) continue;
                        string css = Path.Combine(_templateDir, template + ".css");
                        _bindings.Add(new Binding
                        {
                            Plugin = plugin,
                            TemplateId = template,
                            HtmlPath = html,
                            CssPath = File.Exists(css) ? css : string.Empty
                        });
                    }
                }
                if (_bindings.Count > 0)
                {
                    Logger.Info("[HintChorus] HTML UI 已接管插件: " + string.Join(", ", _bindings.Select(b => b.Plugin + "→" + b.TemplateId)));
                }
            }
            catch (Exception ex)
            {
                UiLog.Report("HtmlUiLoad", ex);
            }
        }

        private static string Extract(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
        }

        private Binding? FindBinding(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            Binding? prefix = null;
            foreach (Binding b in _bindings)
            {
                if (string.Equals(b.Plugin, owner, StringComparison.OrdinalIgnoreCase)) return b;
                if (owner.StartsWith(b.Plugin + ".", StringComparison.OrdinalIgnoreCase)) prefix = prefix ?? b;
                else if (b.Plugin.StartsWith(owner + ".", StringComparison.OrdinalIgnoreCase)) prefix = prefix ?? b;
            }
            return prefix;
        }

        /// <summary>把当前帧该玩家的范围内插件行渲染到 DisplayKit；ownerLines 为 null 时清理全部。</summary>
        public void Render(ReferenceHub hub, Dictionary<string, List<string>>? ownerLines)
        {
            EnsureLoaded();
            if (_bindings.Count == 0 || hub == null) return;
            if (!_canvases.TryGetValue(hub, out Dictionary<string, CanvasEntry>? entries))
            {
                entries = new Dictionary<string, CanvasEntry>(StringComparer.OrdinalIgnoreCase);
                _canvases[hub] = entries;
            }

            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ownerLines != null)
            {
                foreach (KeyValuePair<string, List<string>> kv in ownerLines)
                {
                    if (kv.Value == null || kv.Value.Count == 0) continue;
                    Binding? binding = FindBinding(kv.Key);
                    if (binding == null) continue;
                    active.Add(kv.Key);
                    string plain = StripTmp(string.Join("\n", kv.Value.Select(StripTmp)));
                    if (plain.Trim().Length == 0) continue;

                    bool created = false;
                    if (!entries.TryGetValue(kv.Key, out CanvasEntry? entry))
                    {
                        entry = CreateEntry(hub, kv.Key, binding);
                        if (entry == null) continue;
                        entries[kv.Key] = entry;
                        created = true;
                    }
                    UpdateEntry(entry, kv.Key, plain);
                    if (created)
                    {
                        try { entry.Canvas.Spawn(hub); }
                        catch (Exception ex)
                        {
                            Logger.Warn("[HintChorus] HTML UI Spawn 失败: " + ex.Message);
                            DestroyEntry(entry);
                            entries.Remove(kv.Key);
                        }
                    }
                }
            }

            // 清理已经不再有内容的插件画布
            List<string>? stale = null;
            foreach (string key in entries.Keys)
            {
                if (!active.Contains(key)) (stale ??= new List<string>()).Add(key);
            }
            if (stale != null)
            {
                foreach (string key in stale)
                {
                    if (entries.TryGetValue(key, out CanvasEntry? e)) DestroyEntry(e);
                    entries.Remove(key);
                }
            }
        }

        private CanvasEntry? CreateEntry(ReferenceHub hub, string owner, Binding binding)
        {
            try
            {
                HtmlDocument? doc = GetDocument(binding);
                if (doc == null) return null;
                DisplayCanvas canvas = DisplayCanvas.Create();
                canvas.DefaultVisibility = CanvasVisibility.Visible;
                canvas.SortOrder = 80;
                canvas.Flex.Direction = FlexDirection.Column;
                canvas.Flex.Grow = 1f;
                canvas.Size.Width = Length.Percent(100f);
                canvas.Size.Height = Length.Percent(100f);
                canvas.Align.AlignItems = UnityEngine.UIElements.Align.Center;
                canvas.Align.JustifyContent = UnityEngine.UIElements.Justify.FlexEnd;
                canvas.Spacing.PaddingBottom = new Length(118f, LengthUnit.Pixel);
                HtmlView view = HtmlCssBuilder.Build(canvas, doc);
                return new CanvasEntry { Canvas = canvas, View = view, TemplateId = binding.TemplateId };
            }
            catch (Exception ex)
            {
                Logger.Warn("[HintChorus] HTML UI 创建失败 (" + owner + "): " + ex.GetType().Name + ": " + ex.Message);
                UiLog.Report("HtmlUiCreate", ex);
                return null;
            }
        }

        private HtmlDocument? GetDocument(Binding binding)
        {
            if (_docCache.TryGetValue(binding.TemplateId, out HtmlDocument? cached)) return cached;
            string html = File.ReadAllText(binding.HtmlPath, Encoding.UTF8);
            string css = binding.CssPath.Length > 0 && File.Exists(binding.CssPath)
                ? File.ReadAllText(binding.CssPath, Encoding.UTF8)
                : string.Empty;
            HtmlDocument doc = HtmlCssBuilder.Parse(html, css);
            HtmlCssBuilder.ApplyCss(doc);
            _docCache[binding.TemplateId] = doc;
            return doc;
        }

        private void UpdateEntry(CanvasEntry entry, string owner, string text)
        {
            string key = owner + "\n" + text;
            if (entry.LastKey == key) return;
            entry.LastKey = key;
            entry.Seq++;
            string uiid = "HC-" + Fnv(owner).ToString("X8");
            foreach (TextBinding tb in entry.View.Texts)
            {
                string content = tb.Template
                    .Replace("{{text}}", text)
                    .Replace("{{plugin}}", owner)
                    .Replace("{{surface}}", "Hint")
                    .Replace("{{uiid}}", uiid)
                    .Replace("{{seq}}", entry.Seq.ToString())
                    .Trim();
                if (!string.Equals(tb.Element.Content, content, StringComparison.Ordinal))
                {
                    tb.Element.Content = content;
                }
            }
        }

        private void DestroyEntry(CanvasEntry entry)
        {
            try { entry.Canvas?.Destroy(); } catch { }
        }

        public void Prune(List<ReferenceHub> alive)
        {
            if (_canvases.Count == 0) return;
            var aliveSet = new HashSet<ReferenceHub>(alive);
            List<ReferenceHub>? dead = null;
            foreach (ReferenceHub hub in _canvases.Keys)
            {
                if (hub == null || !aliveSet.Contains(hub)) (dead ??= new List<ReferenceHub>()).Add(hub);
            }
            if (dead == null) return;
            foreach (ReferenceHub hub in dead)
            {
                if (_canvases.TryGetValue(hub, out Dictionary<string, CanvasEntry>? entries))
                {
                    foreach (CanvasEntry e in entries.Values) DestroyEntry(e);
                    _canvases.Remove(hub);
                }
            }
        }

        public void Clear()
        {
            foreach (Dictionary<string, CanvasEntry> entries in _canvases.Values)
            {
                foreach (CanvasEntry e in entries.Values) DestroyEntry(e);
            }
            _canvases.Clear();
        }

        private static string StripTmp(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string s = Regex.Replace(text,
                "</?(color|size|b|i|u|s|mark|font|voffset|pos|line-height|line-indent|align|alpha|rotate|cspace|indent|margin|mspace|nobr|noparse|space|lowercase|uppercase|smallcaps|sprite|style)[^>]*>",
                string.Empty, RegexOptions.IgnoreCase);
            s = Regex.Replace(s, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, "<[^>]+>", string.Empty);
            return s.Trim();
        }

        private static uint Fnv(string text)
        {
            uint hash = 2166136261u;
            foreach (char c in text ?? string.Empty) { hash ^= c; hash *= 16777619u; }
            return hash;
        }
    }
}
