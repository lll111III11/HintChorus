using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DisplayKit.Elements;
using DisplayKit.Enums;
using UnityEngine;
using UnityEngine.UIElements;

namespace HintChorus.Core.HtmlUi
{
    internal sealed class HtmlNode
    {
        public string Tag = "div";
        public bool IsText;
        public string Text = string.Empty;
        public readonly Dictionary<string, string> Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<HtmlNode> Children = new List<HtmlNode>();
        public readonly Dictionary<string, string> Style = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class HtmlDocument
    {
        public readonly List<HtmlNode> Roots = new List<HtmlNode>();
        public string Css = string.Empty;
    }

    internal sealed class TextBinding
    {
        public DisplayText Element;
        public string Template = string.Empty;
    }

    internal sealed class HtmlView
    {
        public readonly List<TextBinding> Texts = new List<TextBinding>();
    }

    /// <summary>
    /// 极简 HTML + CSS 解析器：把模板片段（HTML 标签 + 内联/样式表 CSS）转换成 DisplayKit 元素树。
    /// </summary>
    internal static class HtmlCssBuilder
    {
        private static readonly HashSet<string> VoidTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "br", "hr", "img", "input", "meta", "link"
        };

        public static HtmlDocument Parse(string html, string externalCss)
        {
            var doc = new HtmlDocument();
            var styleBlocks = new StringBuilder();
            string cleaned = Regex.Replace(html ?? string.Empty, "<style[^>]*>(.*?)</style>", m =>
            {
                styleBlocks.AppendLine(m.Groups[1].Value);
                return string.Empty;
            }, RegexOptions.Singleline | RegexOptions.IgnoreCase);
            doc.Css = (externalCss ?? string.Empty) + "\n" + styleBlocks;

            var stack = new Stack<HtmlNode>();
            var roots = doc.Roots;
            int i = 0;
            while (i < cleaned.Length)
            {
                if (cleaned[i] == '<')
                {
                    if (string.Compare(cleaned, i, "<!--", 0, 4, StringComparison.Ordinal) == 0)
                    {
                        int end = cleaned.IndexOf("-->", i + 4, StringComparison.Ordinal);
                        i = end < 0 ? cleaned.Length : end + 3;
                        continue;
                    }
                    int close = cleaned.IndexOf('>', i + 1);
                    if (close < 0) break;
                    string inside = cleaned.Substring(i + 1, close - i - 1).Trim();
                    i = close + 1;
                    if (inside.Length == 0) continue;
                    if (inside[0] == '/')
                    {
                        string name = inside.Substring(1).Trim().ToLowerInvariant();
                        while (stack.Count > 0)
                        {
                            HtmlNode popped = stack.Pop();
                            if (popped.Tag == name) break;
                        }
                        continue;
                    }
                    bool selfClose = inside.EndsWith("/", StringComparison.Ordinal);
                    if (selfClose) inside = inside.Substring(0, inside.Length - 1).Trim();
                    int sp = 0;
                    while (sp < inside.Length && !char.IsWhiteSpace(inside[sp])) sp++;
                    string tag = inside.Substring(0, sp).ToLowerInvariant();
                    string attrText = sp < inside.Length ? inside.Substring(sp).Trim() : string.Empty;
                    var node = new HtmlNode { Tag = tag };
                    ParseAttributes(attrText, node.Attributes);
                    if (tag == "br")
                    {
                        AddChild(stack, roots, new HtmlNode { IsText = true, Text = "\n" });
                        continue;
                    }
                    if (tag == "style" || tag == "script")
                    {
                        int endTag = cleaned.IndexOf("</" + tag + ">", i, StringComparison.OrdinalIgnoreCase);
                        i = endTag < 0 ? cleaned.Length : endTag + tag.Length + 3;
                        continue;
                    }
                    AddChild(stack, roots, node);
                    if (!selfClose && !VoidTags.Contains(tag))
                    {
                        stack.Push(node);
                    }
                }
                else
                {
                    int next = cleaned.IndexOf('<', i);
                    if (next < 0) next = cleaned.Length;
                    string raw = cleaned.Substring(i, next - i);
                    i = next;
                    string text = DecodeEntities(Regex.Replace(raw, "\\s+", " "));
                    if (text.Length > 0)
                    {
                        AddChild(stack, roots, new HtmlNode { IsText = true, Text = text });
                    }
                }
            }
            return doc;
        }

        private static void AddChild(Stack<HtmlNode> stack, List<HtmlNode> roots, HtmlNode child)
        {
            if (stack.Count == 0) roots.Add(child);
            else stack.Peek().Children.Add(child);
        }

        private static void ParseAttributes(string text, Dictionary<string, string> attrs)
        {
            foreach (Match m in Regex.Matches(text, "([A-Za-z0-9_:-]+)(?:\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+)))?"))
            {
                string name = m.Groups[1].Value;
                string val = m.Groups[2].Success ? m.Groups[2].Value
                    : m.Groups[3].Success ? m.Groups[3].Value
                    : m.Groups[4].Success ? m.Groups[4].Value : string.Empty;
                attrs[name] = val;
            }
        }

        private static string DecodeEntities(string s)
        {
            return s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
                .Replace("&quot;", "\"").Replace("&#39;", "'");
        }

        private sealed class CssRule
        {
            public string Selector = string.Empty;
            public Dictionary<string, string> Decls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public static void ApplyCss(HtmlDocument doc)
        {
            List<CssRule> rules = ParseCss(doc.Css);
            foreach (HtmlNode root in doc.Roots)
            {
                ApplyNode(root, rules, new List<HtmlNode>());
            }
        }

        private static List<CssRule> ParseCss(string css)
        {
            var rules = new List<CssRule>();
            if (string.IsNullOrWhiteSpace(css)) return rules;
            string clean = Regex.Replace(css, "/\\*.*?\\*/", string.Empty, RegexOptions.Singleline);
            foreach (Match m in Regex.Matches(clean, "([^{}]+)\\{([^{}]*)\\}"))
            {
                string selectorGroup = m.Groups[1].Value.Trim();
                if (selectorGroup.StartsWith("@", StringComparison.Ordinal)) continue;
                Dictionary<string, string> decls = ParseDecls(m.Groups[2].Value);
                foreach (string sel in selectorGroup.Split(','))
                {
                    string s = sel.Trim();
                    if (s.Length == 0) continue;
                    rules.Add(new CssRule { Selector = s, Decls = decls });
                }
            }
            return rules;
        }

        private static Dictionary<string, string> ParseDecls(string body)
        {
            var decls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in SplitOutsideParens(body, ';'))
            {
                int colon = part.IndexOf(':');
                if (colon <= 0) continue;
                string key = part.Substring(0, colon).Trim().ToLowerInvariant();
                string val = part.Substring(colon + 1).Trim();
                if (key.Length > 0 && val.Length > 0) decls[key] = val;
            }
            return decls;
        }

        private static IEnumerable<string> SplitOutsideParens(string text, char sep)
        {
            var sb = new StringBuilder();
            int depth = 0;
            foreach (char c in text)
            {
                if (c == '(') depth++;
                else if (c == ')') depth = Math.Max(0, depth - 1);
                if (c == sep && depth == 0)
                {
                    yield return sb.ToString();
                    sb.Clear();
                }
                else sb.Append(c);
            }
            if (sb.Length > 0) yield return sb.ToString();
        }

        private static void ApplyNode(HtmlNode node, List<CssRule> rules, List<HtmlNode> ancestors)
        {
            if (!node.IsText)
            {
                foreach (CssRule rule in rules)
                {
                    if (MatchesSelector(node, rule.Selector, ancestors))
                    {
                        foreach (KeyValuePair<string, string> kv in rule.Decls) node.Style[kv.Key] = kv.Value;
                    }
                }
                if (node.Attributes.TryGetValue("style", out string inline))
                {
                    foreach (KeyValuePair<string, string> kv in ParseDecls(inline)) node.Style[kv.Key] = kv.Value;
                }
            }
            ancestors.Add(node);
            foreach (HtmlNode child in node.Children) ApplyNode(child, rules, ancestors);
            ancestors.RemoveAt(ancestors.Count - 1);
        }

        private static bool MatchesSelector(HtmlNode node, string selector, List<HtmlNode> ancestors)
        {
            if (selector.IndexOf(':') >= 0) return false;
            string[] parts = selector.Split(new[] { ' ', '>' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            if (!MatchesSimple(node, parts[parts.Length - 1])) return false;
            int ai = ancestors.Count - 1;
            for (int pi = parts.Length - 2; pi >= 0; pi--)
            {
                bool found = false;
                while (ai >= 0)
                {
                    HtmlNode anc = ancestors[ai--];
                    if (!anc.IsText && MatchesSimple(anc, parts[pi])) { found = true; break; }
                }
                if (!found) return false;
            }
            return true;
        }

        private static bool MatchesSimple(HtmlNode node, string simple)
        {
            if (node.IsText) return false;
            if (simple == "*") return true;
            int i = 0;
            var tag = new StringBuilder();
            while (i < simple.Length && simple[i] != '.' && simple[i] != '#')
            {
                tag.Append(simple[i]);
                i++;
            }
            if (tag.Length > 0 && !string.Equals(tag.ToString(), node.Tag, StringComparison.OrdinalIgnoreCase)) return false;
            while (i < simple.Length)
            {
                char kind = simple[i++];
                int start = i;
                while (i < simple.Length && simple[i] != '.' && simple[i] != '#') i++;
                string name = simple.Substring(start, i - start);
                if (kind == '.')
                {
                    string classes = node.Attributes.TryGetValue("class", out string c) ? c : string.Empty;
                    bool hit = false;
                    foreach (string cls in classes.Split(' '))
                    {
                        if (string.Equals(cls, name, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
                    }
                    if (!hit) return false;
                }
                else if (kind == '#')
                {
                    if (!node.Attributes.TryGetValue("id", out string id) || !string.Equals(id, name, StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            return true;
        }

        // ───────────────────────────── DisplayKit 构建 ─────────────────────────────

        public static HtmlView Build(DisplayElement parent, HtmlDocument doc)
        {
            var view = new HtmlView();
            var host = parent.AddElement();
            host.Flex.Direction = FlexDirection.Column;
            host.Align.AlignItems = UnityEngine.UIElements.Align.Center;
            host.Size.Width = Length.Percent(100f);
            host.Flex.Grow = 0f;
            host.Display.Display = DisplayStyle.Flex;
            foreach (HtmlNode node in doc.Roots)
            {
                BuildNode(host, node, view, new Color(1f, 1f, 1f, 1f));
            }
            return view;
        }

        private static void BuildNode(DisplayElement parent, HtmlNode node, HtmlView view, Color inheritedColor)
        {
            if (node.IsText)
            {
                string text = node.Text ?? string.Empty;
                if (text.Length == 0) return;
                DisplayText t = parent.AddText(text);
                t.Text.Color = inheritedColor;
                t.Text.Wrap = WhiteSpace.Normal;
                view.Texts.Add(new TextBinding { Element = t, Template = text });
                return;
            }

            bool hasElementChild = false;
            bool hasTextChild = false;
            foreach (HtmlNode c in node.Children)
            {
                if (c.IsText) { if (!string.IsNullOrWhiteSpace(c.Text)) hasTextChild = true; }
                else hasElementChild = true;
            }
            bool isLeafText = !hasElementChild && hasTextChild;

            if (isLeafText)
            {
                var sb = new StringBuilder();
                foreach (HtmlNode c in node.Children)
                {
                    if (c.IsText) sb.Append(c.Text);
                    else if (c.Tag == "br") sb.Append('\n');
                }
                string raw = sb.ToString();
                DisplayText t = parent.AddText(raw);
                t.Text.Font = DisplayKit.Enums.FontType.RobotoRegular;
                t.Text.FontSize = 18f;
                t.Text.Color = inheritedColor;
                t.Text.Wrap = WhiteSpace.Normal;
                ApplyStyle(t, node.Style, true, ref inheritedColor);
                view.Texts.Add(new TextBinding { Element = t, Template = raw });
                return;
            }

            DisplayElement el = parent.AddElement();
            el.Flex.Direction = FlexDirection.Column;
            el.Align.AlignItems = UnityEngine.UIElements.Align.FlexStart;
            el.Align.JustifyContent = UnityEngine.UIElements.Justify.FlexStart;
            el.Display.Display = DisplayStyle.Flex;
            ApplyStyle(el, node.Style, false, ref inheritedColor);

            float gap = ParseFloat(node.Style.TryGetValue("gap", out string gapText) ? gapText : null, 0f);
            bool row = node.Style.TryGetValue("flex-direction", out string fd) && fd.Trim().StartsWith("row", StringComparison.OrdinalIgnoreCase);
            bool first = true;
            foreach (HtmlNode c in node.Children)
            {
                if (c.IsText)
                {
                    if (string.IsNullOrWhiteSpace(c.Text)) continue;
                    DisplayText t = el.AddText(c.Text.Trim());
                    t.Text.Color = inheritedColor;
                    t.Text.Wrap = WhiteSpace.Normal;
                    t.Spacing.MarginLeft = (gap > 0f && !first && row) ? gap : 0f;
                    t.Spacing.MarginTop = (gap > 0f && !first && !row) ? gap : 0f;
                    view.Texts.Add(new TextBinding { Element = t, Template = c.Text.Trim() });
                }
                else
                {
                    BuildNode(el, c, view, inheritedColor);
                }
                first = false;
            }
            // 子元素间距（gap）近似：在容器内给后续子元素补 margin
            if (gap > 0f && el.Children.Count > 1)
            {
                for (int ci = 1; ci < el.Children.Count; ci++)
                {
                    if (el.Children[ci] is DisplayElement de)
                    {
                        if (row) de.Spacing.MarginLeft = gap;
                        else de.Spacing.MarginTop = gap;
                    }
                    else if (el.Children[ci] is DisplayText dt)
                    {
                        if (row) dt.Spacing.MarginLeft = gap;
                        else dt.Spacing.MarginTop = gap;
                    }
                }
            }
        }

        private static void ApplyStyle(DisplayElement el, Dictionary<string, string> s, bool isText, ref Color inheritedColor)
        {
            ApplyCommon(el, s, isText, ref inheritedColor);
        }

        private static void ApplyStyle(DisplayText el, Dictionary<string, string> s, bool isText, ref Color inheritedColor)
        {
            ApplyCommon(el, s, isText, ref inheritedColor);
        }

        private static void ApplyCommon<T>(Element<T> el, Dictionary<string, string> s, bool isText, ref Color inheritedColor) where T : VisualElement, new()
        {
            if (s.TryGetValue("color", out string colorText) && TryColor(colorText, out Color ownColor))
            {
                inheritedColor = ownColor;
                el.Text.Color = ownColor;
            }
            if (s.TryGetValue("display", out string disp))
            {
                string d = disp.Trim().ToLowerInvariant();
                if (d == "none") el.Display.Display = DisplayStyle.None;
                else el.Display.Display = DisplayStyle.Flex;
            }
            if (s.TryGetValue("opacity", out string op)) el.Display.Opacity = ParseFloat(op, 1f);
            if (s.TryGetValue("overflow", out string ov)) el.Display.Overflow = ov.Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase) ? Overflow.Hidden : Overflow.Visible;

            if (s.TryGetValue("flex-direction", out string dir)) el.Flex.Direction = ParseDirection(dir);
            if (s.TryGetValue("flex-wrap", out string wrap)) el.Flex.Wrap = wrap.Trim().Equals("wrap", StringComparison.OrdinalIgnoreCase) ? Wrap.Wrap : Wrap.NoWrap;
            if (s.TryGetValue("flex-grow", out string grow)) el.Flex.Grow = ParseFloat(grow, 0f);
            if (s.TryGetValue("flex-shrink", out string shrink)) el.Flex.Shrink = ParseFloat(shrink, 1f);
            if (s.TryGetValue("flex-basis", out string basis) && TryLength(basis, out Length lb)) el.Flex.Basis = lb;

            if (s.TryGetValue("align-items", out string ai)) el.Align.AlignItems = ParseAlign(ai);
            if (s.TryGetValue("align-self", out string aself)) el.Align.AlignSelf = ParseAlign(aself);
            if (s.TryGetValue("align-content", out string ac)) el.Align.AlignContent = ParseAlign(ac);
            if (s.TryGetValue("justify-content", out string jc)) el.Align.JustifyContent = ParseJustify(jc);

            if (s.TryGetValue("width", out string w) && TryLength(w, out Length lw)) el.Size.Width = lw;
            if (s.TryGetValue("height", out string h) && TryLength(h, out Length lh)) el.Size.Height = lh;
            if (s.TryGetValue("min-width", out string mw) && TryLength(mw, out Length lmw)) el.Size.MinWidth = lmw;
            if (s.TryGetValue("min-height", out string mh) && TryLength(mh, out Length lmh)) el.Size.MinHeight = lmh;
            if (s.TryGetValue("max-width", out string xw) && TryLength(xw, out Length lxw)) el.Size.MaxWidth = lxw;
            if (s.TryGetValue("max-height", out string xh) && TryLength(xh, out Length lxh)) el.Size.MaxHeight = lxh;

            if (s.TryGetValue("background-color", out string bg) && TryColor(bg, out Color bgc)) el.Background.Color = bgc;
            else if (s.TryGetValue("background", out string bgs) && TryColor(FirstColorToken(bgs), out Color bgc2)) el.Background.Color = bgc2;

            ApplyBorder(el, s);
            ApplySpacing(el, s);

            if (s.TryGetValue("position", out string pos))
            {
                el.Position.Position = pos.Trim().Equals("absolute", StringComparison.OrdinalIgnoreCase)
                    ? UnityEngine.UIElements.Position.Absolute
                    : UnityEngine.UIElements.Position.Relative;
            }
            if (s.TryGetValue("top", out string top) && TryLength(top, out Length ltop)) el.Position.Top = ltop;
            if (s.TryGetValue("right", out string right) && TryLength(right, out Length lright)) el.Position.Right = lright;
            if (s.TryGetValue("bottom", out string bottom) && TryLength(bottom, out Length lbottom)) el.Position.Bottom = lbottom;
            if (s.TryGetValue("left", out string left) && TryLength(left, out Length lleft)) el.Position.Left = lleft;

            if (s.TryGetValue("font-size", out string fs)) el.Text.FontSize = ParseFloat(fs, 18f);
            if (s.TryGetValue("font-family", out string ff)) el.Text.Font = ParseFont(ff, s);
            if (s.TryGetValue("font-weight", out string fw) && el.Text.Font == DisplayKit.Enums.FontType.Default)
            {
                if (fw.Trim().Equals("bold", StringComparison.OrdinalIgnoreCase) || ParseFloat(fw, 400f) >= 600f)
                    el.Text.Font = DisplayKit.Enums.FontType.RobotoBold;
            }
            if (s.TryGetValue("text-align", out string ta)) el.Text.Align = ParseTextAlign(ta);
            if (s.TryGetValue("white-space", out string ws))
            {
                string wsv = ws.Trim().ToLowerInvariant();
                el.Text.Wrap = (wsv == "nowrap" || wsv == "pre") ? WhiteSpace.NoWrap : WhiteSpace.Normal;
            }
            if (s.TryGetValue("letter-spacing", out string ls)) el.Text.LetterSpacing = ParseFloat(ls, 0f);
            if (s.TryGetValue("text-overflow", out string to))
            {
                el.Text.Overflow = to.Trim().Equals("ellipsis", StringComparison.OrdinalIgnoreCase) ? TextOverflow.Ellipsis : TextOverflow.Clip;
            }
        }

        private static void ApplyBorder<T>(Element<T> el, Dictionary<string, string> s) where T : VisualElement, new()
        {
            if (s.TryGetValue("border", out string b))
            {
                string[] parts = SplitValues(b);
                foreach (string p in parts)
                {
                    if (TryLength(p, out Length bl)) { el.Border.Width = bl.value; }
                    else if (TryColor(p, out Color col)) { el.Border.Color = col; }
                }
            }
            if (s.TryGetValue("border-width", out string bw))
            {
                if (TryLength(bw, out Length l)) el.Border.Width = l.value;
            }
            if (s.TryGetValue("border-color", out string bc) && TryColor(bc, out Color col2)) el.Border.Color = col2;
            if (s.TryGetValue("border-radius", out string br) && TryLength(br, out Length lr)) el.Border.Radius = lr;
            if (s.TryGetValue("border-left-color", out string blc) && TryColor(blc, out Color cl)) el.Border.LeftColor = cl;
            if (s.TryGetValue("border-right-color", out string brc) && TryColor(brc, out Color cr)) el.Border.RightColor = cr;
            if (s.TryGetValue("border-top-color", out string btc) && TryColor(btc, out Color ct)) el.Border.TopColor = ct;
            if (s.TryGetValue("border-bottom-color", out string bbc) && TryColor(bbc, out Color cb)) el.Border.BottomColor = cb;
            if (s.TryGetValue("border-left-width", out string blw) && TryLength(blw, out Length ll)) el.Border.LeftWidth = ll.value;
            if (s.TryGetValue("border-right-width", out string brw) && TryLength(brw, out Length lrw)) el.Border.RightWidth = lrw.value;
            if (s.TryGetValue("border-top-width", out string btw) && TryLength(btw, out Length ltw)) el.Border.TopWidth = ltw.value;
            if (s.TryGetValue("border-bottom-width", out string bbw) && TryLength(bbw, out Length lbw)) el.Border.BottomWidth = lbw.value;
        }

        private static void ApplySpacing<T>(Element<T> el, Dictionary<string, string> s) where T : VisualElement, new()
        {
            if (s.TryGetValue("padding", out string pad)) AssignBox(pad, (a, b, c, d) =>
            {
                if (a >= 0) el.Spacing.PaddingTop = a;
                if (b >= 0) el.Spacing.PaddingRight = b;
                if (c >= 0) el.Spacing.PaddingBottom = c;
                if (d >= 0) el.Spacing.PaddingLeft = d;
            });
            if (s.TryGetValue("margin", out string mar)) AssignBox(mar, (a, b, c, d) =>
            {
                if (a >= 0) el.Spacing.MarginTop = a;
                if (b >= 0) el.Spacing.MarginRight = b;
                if (c >= 0) el.Spacing.MarginBottom = c;
                if (d >= 0) el.Spacing.MarginLeft = d;
            });
            if (TrySide(s, "padding-top", out float v)) el.Spacing.PaddingTop = v;
            if (TrySide(s, "padding-right", out v)) el.Spacing.PaddingRight = v;
            if (TrySide(s, "padding-bottom", out v)) el.Spacing.PaddingBottom = v;
            if (TrySide(s, "padding-left", out v)) el.Spacing.PaddingLeft = v;
            if (TrySide(s, "margin-top", out v)) el.Spacing.MarginTop = v;
            if (TrySide(s, "margin-right", out v)) el.Spacing.MarginRight = v;
            if (TrySide(s, "margin-bottom", out v)) el.Spacing.MarginBottom = v;
            if (TrySide(s, "margin-left", out v)) el.Spacing.MarginLeft = v;
        }

        private static bool TrySide(Dictionary<string, string> s, string key, out float value)
        {
            value = 0f;
            return s.TryGetValue(key, out string raw) && TryLength(raw, out Length l) && (value = l.value) >= 0f;
        }

        private static void AssignBox(string text, Action<float, float, float, float> apply)
        {
            string[] parts = SplitValues(text);
            if (parts.Length == 0) return;
            float[] v = new float[4];
            for (int i = 0; i < 4; i++)
            {
                string p = parts[Math.Min(i, parts.Length - 1)];
                v[i] = (i < 2 && parts.Length == 2 && i == 1) ? ParseLengthValue(parts[1]) : ParseLengthValue(p);
            }
            if (parts.Length == 1) apply(v[0], v[0], v[0], v[0]);
            else if (parts.Length == 2) apply(v[0], v[1], v[0], v[1]);
            else if (parts.Length == 3) apply(v[0], v[1], v[2], v[1]);
            else apply(v[0], v[1], v[2], v[3]);
        }

        private static float ParseLengthValue(string text)
        {
            return TryLength(text, out Length l) ? l.value : 0f;
        }

        private static string[] SplitValues(string text)
        {
            var list = new List<string>();
            foreach (string part in Regex.Split(text.Trim(), "\\s+(?![^()]*\\))"))
            {
                if (part.Length > 0) list.Add(part);
            }
            return list.ToArray();
        }

        private static string FirstColorToken(string text)
        {
            foreach (string token in Regex.Matches(text, "rgba?\\([^)]*\\)|#[0-9A-Fa-f]{3,8}|[A-Za-z]+").Cast<Match>().Select(m => m.Value))
            {
                if (TryColor(token, out _)) return token;
            }
            return text;
        }

        private static bool TryLength(string text, out Length length)
        {
            length = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string v = text.Trim().ToLowerInvariant();
            if (v == "auto" || v == "none") return false;
            if (v.EndsWith("%", StringComparison.Ordinal))
            {
                if (float.TryParse(v.Substring(0, v.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float p))
                {
                    length = Length.Percent(p);
                    return true;
                }
                return false;
            }
            if (v.EndsWith("px", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 2);
            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float px))
            {
                length = new Length(px, LengthUnit.Pixel);
                return true;
            }
            return false;
        }

        private static float ParseFloat(string text, float fallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            string v = text.Trim().ToLowerInvariant();
            if (v.EndsWith("px", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 2);
            if (v.EndsWith("em", StringComparison.Ordinal) && float.TryParse(v.Substring(0, v.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out float em)) return em * 16f;
            return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float r) ? r : fallback;
        }

        private static bool TryColor(string text, out Color color)
        {
            color = new Color(1f, 1f, 1f, 1f);
            if (string.IsNullOrWhiteSpace(text)) return false;
            string v = text.Trim().ToLowerInvariant();
            if (v.StartsWith("#", StringComparison.Ordinal))
            {
                string hex = v.Substring(1);
                if (hex.Length == 3) hex = new string(new[] { hex[0], hex[0], hex[1], hex[1], hex[2], hex[2] });
                if (hex.Length == 4) hex = new string(new[] { hex[0], hex[0], hex[1], hex[1], hex[2], hex[2], hex[3], hex[3] });
                if (hex.Length == 6 || hex.Length == 8)
                {
                    if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint num)) return false;
                    byte r, g, b, a = 255;
                    if (hex.Length == 6) { r = (byte)(num >> 16); g = (byte)(num >> 8); b = (byte)num; }
                    else { r = (byte)(num >> 24); g = (byte)(num >> 16); b = (byte)(num >> 8); a = (byte)num; }
                    color = new Color(r / 255f, g / 255f, b / 255f, a / 255f);
                    return true;
                }
                return false;
            }
            Match m = Regex.Match(v, "^rgba?\\(([^)]+)\\)$");
            if (m.Success)
            {
                string[] p = m.Groups[1].Value.Split(',');
                if (p.Length >= 3
                    && float.TryParse(p[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
                    && float.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
                    && float.TryParse(p[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
                {
                    float a = 1f;
                    if (p.Length >= 4 && float.TryParse(p[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float av)) a = av;
                    color = new Color(r / 255f, g / 255f, b / 255f, Mathf.Clamp01(a));
                    return true;
                }
                return false;
            }
            switch (v)
            {
                case "transparent": color = new Color(0f, 0f, 0f, 0f); return true;
                case "white": color = Color.white; return true;
                case "black": color = Color.black; return true;
                case "red": color = Color.red; return true;
                case "green": color = new Color(0f, 0.5f, 0f, 1f); return true;
                case "blue": color = Color.blue; return true;
                case "yellow": color = Color.yellow; return true;
                case "orange": color = new Color(1f, 0.647f, 0f, 1f); return true;
                case "gray":
                case "grey": color = Color.gray; return true;
                case "cyan": color = Color.cyan; return true;
                case "magenta": color = Color.magenta; return true;
                case "silver": color = new Color(0.75f, 0.75f, 0.75f, 1f); return true;
                case "gold": color = new Color(1f, 0.843f, 0f, 1f); return true;
            }
            return false;
        }

        private static FlexDirection ParseDirection(string v)
        {
            switch (v.Trim().ToLowerInvariant())
            {
                case "row": return FlexDirection.Row;
                case "row-reverse": return FlexDirection.RowReverse;
                case "column-reverse": return FlexDirection.ColumnReverse;
                default: return FlexDirection.Column;
            }
        }

        private static UnityEngine.UIElements.Align ParseAlign(string v)
        {
            switch (v.Trim().ToLowerInvariant())
            {
                case "center": return UnityEngine.UIElements.Align.Center;
                case "flex-end":
                case "end": return UnityEngine.UIElements.Align.FlexEnd;
                case "stretch": return UnityEngine.UIElements.Align.Stretch;
                case "auto": return UnityEngine.UIElements.Align.Auto;
                default: return UnityEngine.UIElements.Align.FlexStart;
            }
        }

        private static UnityEngine.UIElements.Justify ParseJustify(string v)
        {
            switch (v.Trim().ToLowerInvariant())
            {
                case "center": return UnityEngine.UIElements.Justify.Center;
                case "flex-end":
                case "end": return UnityEngine.UIElements.Justify.FlexEnd;
                case "space-between": return UnityEngine.UIElements.Justify.SpaceBetween;
                case "space-around": return UnityEngine.UIElements.Justify.SpaceAround;
                case "space-evenly": return UnityEngine.UIElements.Justify.SpaceEvenly;
                default: return UnityEngine.UIElements.Justify.FlexStart;
            }
        }

        private static DisplayKit.Enums.FontType ParseFont(string ff, Dictionary<string, string> s)
        {
            string v = ff.ToLowerInvariant();
            bool mono = v.Contains("mono");
            bool bold = v.Contains("bold") || (s.TryGetValue("font-weight", out string fw) && (fw.Trim().Equals("bold", StringComparison.OrdinalIgnoreCase) || ParseFloat(fw, 400f) >= 600f));
            bool italic = v.Contains("italic") || (s.TryGetValue("font-style", out string fs) && fs.Trim().Equals("italic", StringComparison.OrdinalIgnoreCase));
            if (mono)
            {
                if (bold && italic) return DisplayKit.Enums.FontType.RobotoMonoBoldItalic;
                if (bold) return DisplayKit.Enums.FontType.RobotoMonoBold;
                if (italic) return DisplayKit.Enums.FontType.RobotoMonoItalic;
                return DisplayKit.Enums.FontType.RobotoMonoRegular;
            }
            if (bold && italic) return DisplayKit.Enums.FontType.RobotoBoldItalic;
            if (bold) return DisplayKit.Enums.FontType.RobotoBold;
            if (italic) return DisplayKit.Enums.FontType.RobotoItalic;
            if (v.Contains("light")) return DisplayKit.Enums.FontType.RobotoLight;
            if (v.Contains("medium")) return DisplayKit.Enums.FontType.RobotoMedium;
            if (v.Contains("liberation")) return DisplayKit.Enums.FontType.LiberationSans;
            return DisplayKit.Enums.FontType.RobotoRegular;
        }

        private static TextAnchor ParseTextAlign(string v)
        {
            switch (v.Trim().ToLowerInvariant())
            {
                case "center": return TextAnchor.MiddleCenter;
                case "right":
                case "end": return TextAnchor.MiddleRight;
                default: return TextAnchor.MiddleLeft;
            }
        }
    }
}
