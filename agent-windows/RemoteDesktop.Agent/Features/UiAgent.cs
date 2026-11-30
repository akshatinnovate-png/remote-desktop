using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Agent mode: the assistant reads the PC's screen through Windows UI Automation (the
// accessibility tree: buttons, text boxes, list items with their names) and operates
// it with clicks and typing. Works with a text-only model. Risky clicks ask the phone.
// Also adds macros, the terminal, activity and location tools to the assistant.
sealed partial class UiAgent(WindowsFeatures f) : IAiTools
{
    const int MaxElements = 220;
    readonly DesktopThread _ui = new(); // UI Automation calls can be slow: keep them off the capture thread
    readonly Dictionary<int, AutomationElement> _ids = [];

    [GeneratedRegex(@"\b(send|delete|remove|erase|format|uninstall|buy|pay|purchase|order|checkout|transfer|submit|post|publish|sign out|log out|discard|empty recycle|reset|shut ?down|restart)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiskyWords();

    static JsonObject Fn(string name, string description, JsonObject? props = null, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props ?? [],
                ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
            },
        },
    };

    static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public IEnumerable<JsonObject> Definitions(bool agentMode)
    {
        yield return Fn("list_macros", "List the user's saved one-tap macros (id and name).");
        yield return Fn("run_macro", "Run one of the user's saved macros.", new JsonObject { ["id"] = P("string", "Macro id from list_macros") }, "id");
        yield return Fn("get_activity_log", "What happened on the PC recently: sign-ins, USB drives, new apps, connections, wrong passwords, motion alarms.",
            new JsonObject { ["hours"] = P("number", "How many hours back (default 24)") });
        yield return Fn("locate_laptop", "Where the PC is (latitude/longitude, accuracy).");
        yield return Fn("run_powershell", "Run a PowerShell command on the PC as the signed-in user and return its output. Always asks the user first. Use only when no other tool fits.",
            new JsonObject { ["script"] = P("string", "The PowerShell command") }, "script");
        if (!agentMode) yield break;
        yield return Fn("ui_look", "Describe what is on the PC's screen now: the active window and its controls, each with a number. Always look before acting and after the screen changes.");
        yield return Fn("ui_click", "Click a control from the latest ui_look by its number. Set risky=true for anything that sends, deletes, buys, posts or can't be undone.",
            new JsonObject { ["id"] = P("integer", "Control number"), ["risky"] = P("boolean", "True if this click sends, deletes, buys or can't be undone"), ["double"] = P("boolean", "Double-click") }, "id");
        yield return Fn("ui_type", "Type text, into a control by number (replacing its text) or wherever the cursor is.",
            new JsonObject { ["text"] = P("string", "Text to type"), ["id"] = P("integer", "Control number (optional)"), ["enter"] = P("boolean", "Press Enter afterwards") }, "text");
        yield return Fn("ui_keys", "Press a keyboard shortcut, e.g. \"ctrl+l\", \"alt+tab\", \"enter\", \"win+d\", \"ctrl+shift+esc\".",
            new JsonObject { ["combo"] = P("string", "The shortcut") }, "combo");
        yield return Fn("ui_open", "Open an app by name (e.g. \"chrome\", \"notepad\", \"settings\"), a web address, or a file path.",
            new JsonObject { ["target"] = P("string", "App name, URL or path") }, "target");
        yield return Fn("ui_switch", "Bring an open window to the front by (part of) its title.",
            new JsonObject { ["title"] = P("string", "Part of the window title") }, "title");
        yield return Fn("ui_scroll", "Scroll the active window or a control up or down.",
            new JsonObject { ["direction"] = P("string", "up or down"), ["id"] = P("integer", "Control number (optional)") }, "direction");
        yield return Fn("ui_wait", "Wait for the PC (page loading, app starting).", new JsonObject { ["seconds"] = P("number", "1 to 10") }, "seconds");
    }

    public string Prompt(bool agentMode) => agentMode
        ? """

          AGENT MODE: the user wants you to operate the PC's screen yourself.
          - Start with ui_look. After each action you get the new screen; check it worked before moving on.
          - Prefer keyboard shortcuts and ui_open for speed (e.g. open chrome, ctrl+l, type a URL, enter).
          - Set risky=true on clicks that send, post, delete, buy or can't be undone; the user will be asked.
          - Never type passwords, card numbers or one-time codes unless the user gave them in this conversation.
          - If you see a sign-in prompt, an admin (UAC) prompt or the lock screen, stop and tell the user.
          - When done, say briefly what you did and what is on screen now.
          """
        : "\n- For tasks on the PC's screen (opening apps, clicking, filling forms), tell the user to switch on Agent mode.";

    public async Task<string?> RunAsync(string name, JsonObject a, IAssistantUi ui, CancellationToken ct)
    {
        switch (name)
        {
            case "list_macros":
                return new JsonArray(f.Store.List("macros").OfType<JsonObject>().Select(m => (JsonNode)new JsonObject { ["id"] = (string?)m["id"], ["name"] = (string?)m["name"] }).ToArray()).ToJsonString();
            case "run_macro":
            {
                var id = (string?)a["id"] ?? "";
                var m = f.Store.List("macros").OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == id);
                if (m is null) return "No macro with that id.";
                await ui.StepAsync($"Running “{m["name"]}”");
                f.Macros.Start(id, null);
                return "Started.";
            }
            case "get_activity_log":
            {
                var hours = Math.Clamp((double?)a["hours"] ?? 24, 1, 24 * 14);
                await ui.StepAsync("Reading the activity log");
                var events = f.Activity.Recent(150, DateTimeOffset.UtcNow.AddHours(-hours));
                return events.Count == 0 ? "Nothing logged in that time." : string.Join("\n", events.OfType<JsonObject>().Select(e =>
                    $"{DateTimeOffset.FromUnixTimeMilliseconds((long?)e["at"] ?? 0).LocalDateTime:ddd HH:mm} {e["kind"]}: {e["text"]}"));
            }
            case "locate_laptop":
                await ui.StepAsync("Finding the PC's location");
                return (await f.CallAsync("locate", [], NullSink.Instance, ct)).ToJsonString();
            case "run_powershell":
            {
                var script = ((string?)a["script"] ?? "").Trim();
                if (script.Length is 0 or > 4000) return "Empty or too long.";
                if (!await ui.ConfirmAsync($"Run this PowerShell command on the PC?\n\n{script}")) return "The user declined.";
                await ui.StepAsync("Running a command");
                f.Activity.Add("terminal", $"The assistant ran a command: {script[..Math.Min(script.Length, 120)]}");
                var output = await RunAs.PowerShellAsync(script, TimeSpan.FromSeconds(60));
                return output.Trim().Length == 0 ? "(no output)" : output;
            }
            case "ui_look":
                await ui.StepAsync("Looking at the screen");
                return await SnapshotTextAsync();
            case "ui_click":
            {
                var el = Element(a);
                var label = await _ui.Invoke<string>(() => Describe(el));
                var risky = ((bool?)a["risky"] ?? false) || RiskyWords().IsMatch(label);
                if (risky && !await ui.ConfirmAsync($"The assistant wants to click {label}. Allow it?")) return "The user declined. Don't try this again.";
                await ui.StepAsync($"Clicking {Short(label)}");
                await _ui.Invoke(() =>
                {
                    Click(el, (bool?)a["double"] ?? false);
                    return true;
                });
                return await AfterAsync();
            }
            case "ui_type":
            {
                var text = (string?)a["text"] ?? "";
                if (text.Length > 4000) return "Too long.";
                await ui.StepAsync("Typing");
                if (a["id"] is not null)
                {
                    var el = Element(a);
                    var set = await _ui.Invoke(() =>
                    {
                        try
                        {
                            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && !((ValuePattern)vp).Current.IsReadOnly)
                            {
                                ((ValuePattern)vp).SetValue(text);
                                return true;
                            }
                            el.SetFocus();
                        }
                        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ElementNotEnabledException)
                        {
                        }
                        return false;
                    });
                    if (!set) f.Host.Text(text);
                }
                else
                {
                    f.Host.Text(text);
                }
                if ((bool?)a["enter"] == true)
                {
                    await Task.Delay(150, ct);
                    f.Host.Key("Enter", []);
                }
                return await AfterAsync();
            }
            case "ui_keys":
            {
                var parts = ((string?)a["combo"] ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) return "No keys.";
                var key = KeyName(parts[^1]);
                await ui.StepAsync($"Pressing {a["combo"]}");
                f.Host.Key(key, parts[..^1].Select(p => p.ToLowerInvariant() switch { "control" => "ctrl", "windows" or "meta" or "cmd" => "win", var x => x }).ToList());
                return await AfterAsync();
            }
            case "ui_open":
            {
                var target = ((string?)a["target"] ?? "").Trim();
                if (target.Length == 0) return "Nothing to open.";
                await ui.StepAsync($"Opening {target}");
                await OpenAsync(target);
                await Task.Delay(1500, ct);
                return await AfterAsync();
            }
            case "ui_switch":
            {
                var title = (string?)a["title"] ?? "";
                await ui.StepAsync($"Switching to {title}");
                var ok = await _ui.Invoke(() =>
                {
                    var win = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition).OfType<AutomationElement>()
                        .FirstOrDefault(w => SafeName(w).Contains(title, StringComparison.OrdinalIgnoreCase));
                    if (win is null) return false;
                    if (win.TryGetCurrentPattern(WindowPattern.Pattern, out var wp) && ((WindowPattern)wp).Current.WindowVisualState == WindowVisualState.Minimized)
                        ((WindowPattern)wp).SetWindowVisualState(WindowVisualState.Normal);
                    win.SetFocus();
                    return true;
                });
                return ok ? await AfterAsync() : "No open window has that title.";
            }
            case "ui_scroll":
            {
                var down = !string.Equals((string?)a["direction"], "up", StringComparison.OrdinalIgnoreCase);
                await ui.StepAsync(down ? "Scrolling down" : "Scrolling up");
                var done = false;
                if (a["id"] is not null)
                {
                    var el = Element(a);
                    done = await _ui.Invoke(() =>
                    {
                        if (!el.TryGetCurrentPattern(ScrollPattern.Pattern, out var sp)) return false;
                        ((ScrollPattern)sp).ScrollVertical(down ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement);
                        return true;
                    });
                }
                if (!done) f.Host.Wheel(0, down ? 600 : -600);
                return await AfterAsync();
            }
            case "ui_wait":
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((double?)a["seconds"] ?? 2, 0.5, 10)), ct);
                return await SnapshotTextAsync();
        }
        return null;
    }

    static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    static string KeyName(string k) => k.ToLowerInvariant() switch
    {
        "enter" or "return" => "Enter",
        "esc" or "escape" => "Escape",
        "tab" => "Tab",
        "space" => " ",
        "backspace" => "Backspace",
        "delete" or "del" => "Delete",
        "up" => "ArrowUp",
        "down" => "ArrowDown",
        "left" => "ArrowLeft",
        "right" => "ArrowRight",
        "home" => "Home",
        "end" => "End",
        "pageup" => "PageUp",
        "pagedown" => "PageDown",
        var x when x.Length is 2 or 3 && x[0] == 'f' && int.TryParse(x[1..], out _) => x.ToUpperInvariant(),
        var x => x.Length == 1 ? x : k,
    };

    async Task OpenAsync(string target)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
        {
            RunAs.Open(target);
            return;
        }
        if (File.Exists(target) || Directory.Exists(target))
        {
            RunAs.Open(target);
            return;
        }
        var known = target.ToLowerInvariant() switch
        {
            "settings" => "ms-settings:",
            "file explorer" or "explorer" or "files" => "explorer.exe",
            "edge" or "microsoft edge" => "msedge",
            "word" => "winword",
            "powerpoint" => "powerpnt",
            "calculator" => "calc",
            "task manager" => "taskmgr",
            var x => x,
        };
        var output = await RunAs.PowerShellAsync($"try {{ Start-Process {RunAs.Quote(known)}; 'ok' }} catch {{ 'no' }}", TimeSpan.FromSeconds(20));
        if (output.Contains("ok")) return;
        // Not a known program: search for it in the Start menu.
        f.Host.Key("s", ["win"]);
        await Task.Delay(900);
        f.Host.Text(target);
        await Task.Delay(1200);
        f.Host.Key("Enter", []);
    }

    async Task<string> AfterAsync()
    {
        await Task.Delay(700);
        return "Done. New screen:\n" + await SnapshotTextAsync();
    }

    AutomationElement Element(JsonObject a)
    {
        var id = (int?)a["id"] ?? -1;
        lock (_ids)
            return _ids.TryGetValue(id, out var el) ? el : throw new FeatureException($"There's no control {id} on the latest screen. Look again.");
    }

    static string SafeName(AutomationElement e)
    {
        try
        {
            return e.Current.Name ?? "";
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
            return "";
        }
    }

    static string Describe(AutomationElement e)
    {
        try
        {
            var type = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "");
            var name = e.Current.Name;
            return string.IsNullOrWhiteSpace(name) ? $"a {type.ToLowerInvariant()}" : $"the {type.ToLowerInvariant()} “{Short(name.Trim())}”";
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
            return "a control";
        }
    }

    void Click(AutomationElement el, bool dbl)
    {
        try
        {
            if (!dbl)
            {
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var ip))
                {
                    ((InvokePattern)ip).Invoke();
                    return;
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                {
                    ((TogglePattern)tp).Toggle();
                    return;
                }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp))
                {
                    ((SelectionItemPattern)sp).Select();
                    return;
                }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep))
                {
                    var e = (ExpandCollapsePattern)ep;
                    if (e.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) e.Expand();
                    else e.Collapse();
                    return;
                }
            }
            // No pattern (or double-click): click the middle of it with the mouse.
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty) throw new FeatureException("That control isn't visible.");
            ClickAt((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2), dbl);
        }
        catch (ElementNotAvailableException)
        {
            throw new FeatureException("That control is gone. Look again.");
        }
    }

    void ClickAt(int x, int y, bool dbl)
    {
        var screens = Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var b = screens[i].Bounds;
            if (!b.Contains(x, y)) continue;
            var fx = (x - b.X) / (double)b.Width;
            var fy = (y - b.Y) / (double)b.Height;
            var index = f.Host.Screens().Select((s, n) => (s, n)).FirstOrDefault(p => p.s.W == b.Width && p.s.H == b.Height && (p.s.Primary == screens[i].Primary)).n;
            for (int c = 0; c < (dbl ? 2 : 1); c++)
            {
                f.Host.Mouse("move", fx, fy, 0, index);
                f.Host.Mouse("down", fx, fy, 0, index);
                f.Host.Mouse("up", fx, fy, 0, index);
            }
            return;
        }
    }

    // The screen as text: the active window's controls, numbered, plus the other open windows.
    public Task<string> SnapshotTextAsync() => _ui.Invoke(() =>
    {
        lock (_ids) _ids.Clear();
        if (!string.Equals(f.Host.DesktopState(), "normal", StringComparison.Ordinal))
            return "SCREEN: the PC is locked or showing a sign-in or admin prompt. You can't operate it; tell the user to unlock it from the Screen tab.";
        var sb = new StringBuilder("SCREEN\n");
        AutomationElement? active = null;
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero) active = AutomationElement.FromHandle(fg);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException)
        {
        }
        var windows = new List<string>();
        try
        {
            foreach (var w in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition).OfType<AutomationElement>())
            {
                var n = SafeName(w);
                if (n.Length > 0 && n != "Program Manager") windows.Add(Short(n));
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
        }
        sb.Append("Open windows: ").Append(windows.Count == 0 ? "(none)" : string.Join(" | ", windows.Take(15))).Append('\n');
        if (active is null)
        {
            sb.Append("Active window: none (the desktop).\n");
            return sb.ToString();
        }
        sb.Append("Active window: ").Append(SafeName(active)).Append('\n');
        var count = 0;
        var walker = TreeWalker.ControlViewWalker;
        void Walk(AutomationElement e, int depth)
        {
            if (count >= MaxElements || depth > 30) return;
            AutomationElement? child;
            try
            {
                child = walker.GetFirstChild(e);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
            {
                return;
            }
            while (child is not null && count < MaxElements)
            {
                Line(child, depth);
                Walk(child, depth + 1);
                try
                {
                    child = walker.GetNextSibling(child);
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
                {
                    break;
                }
            }
        }
        void Line(AutomationElement e, int depth)
        {
            try
            {
                var c = e.Current;
                if (c.IsOffscreen) return;
                var type = c.ControlType;
                var name = (c.Name ?? "").Trim().Replace('\n', ' ');
                string? value = null;
                if (e.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) value = ((ValuePattern)vp).Current.Value;
                var interactive = type == ControlType.Button || type == ControlType.Edit || type == ControlType.ComboBox || type == ControlType.CheckBox
                                  || type == ControlType.RadioButton || type == ControlType.ListItem || type == ControlType.MenuItem || type == ControlType.TabItem
                                  || type == ControlType.Hyperlink || type == ControlType.TreeItem || type == ControlType.DataItem || type == ControlType.SplitButton
                                  || type == ControlType.Document || type == ControlType.Slider || type == ControlType.MenuBar;
                var text = type == ControlType.Text && name.Length > 0;
                if (!interactive && !text) return;
                if (!interactive && name.Length < 2) return;
                var id = ++count;
                lock (_ids) _ids[id] = e;
                sb.Append(new string(' ', Math.Min(depth, 8))).Append('[').Append(id).Append("] ")
                    .Append(type.ProgrammaticName.Replace("ControlType.", ""));
                if (name.Length > 0) sb.Append(" \"").Append(name.Length > 80 ? name[..80] + "…" : name).Append('"');
                if (!string.IsNullOrEmpty(value) && value != name) sb.Append(" value=\"").Append(value.Length > 120 ? value[..120] + "…" : value).Append('"');
                if (!c.IsEnabled) sb.Append(" (disabled)");
                if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) sb.Append(((TogglePattern)tp).Current.ToggleState == ToggleState.On ? " (on)" : " (off)");
                sb.Append('\n');
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
            {
            }
        }
        Walk(active, 0);
        if (count >= MaxElements) sb.Append("(more controls not listed; scroll or narrow down)\n");
        if (count == 0) sb.Append("(no readable controls: this app doesn't share its contents with accessibility tools)\n");
        return sb.ToString();
    });

    // For tool calls made outside a phone session.
    sealed class NullSink : ISessionSink
    {
        public static readonly NullSink Instance = new();
        public string Id => "none";
        public CancellationToken Closed => CancellationToken.None;
        public Task SendJsonAsync(JsonObject msg) => Task.CompletedTask;
        public Task SendMediaAsync(byte channel, uint seq, byte flags, ReadOnlyMemory<byte> payload) => Task.CompletedTask;
        public Task<bool> ConfirmAsync(string title, string detail) => Task.FromResult(false);
    }
}
