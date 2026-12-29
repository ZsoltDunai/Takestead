using System.Windows;
using Forms = System.Windows.Forms;
using Icon = System.Drawing.Icon;

namespace SteadyRec.App;

internal enum TrayState { Ready, Recording, Paused }

/// <summary>The icon next to the clock: shows what is going on and offers the most important actions.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon = new();
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.ToolStripMenuItem _record, _pause, _switch;
    private readonly Dictionary<TrayState, Icon> _icons = Enum.GetValues<TrayState>().ToDictionary(s => s, Load);
    private Action? _onMessageClick;
    private long _messageUntil;

    public TrayIcon(Action open, Action record, Action pause, Action openFolder, Action exit,
        Func<IReadOnlyList<Source>> sources, Action<Source> switchTo)
    {
        var show = Add("Open SteadyRec", open);
        show.Font = new System.Drawing.Font(show.Font, System.Drawing.FontStyle.Bold);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _record = Add("Record", record);
        _pause = Add("Pause", pause);
        _switch = Add("Go on with", () => { });
        _menu.Opening += (_, _) =>
        {
            _switch.DropDownItems.Clear();
            if (!_switch.Enabled) return;
            foreach (var source in sources())
            {
                string name = source.Name.Length > 60 ? source.Name[..60] + "…" : source.Name;
                _switch.DropDownItems.Add(name.Replace("&", "&&"), null, (_, _) => switchTo(source));
            }
        };
        _menu.Items.Add(new Forms.ToolStripSeparator());
        Add("Open recordings folder", openFolder);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        Add("Exit", exit);

        _icon.ContextMenuStrip = _menu;
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
        _icon.BalloonTipClicked += (_, _) => _onMessageClick?.Invoke();
        _icon.Icon = _icons[TrayState.Ready];
        _icon.Text = "SteadyRec";
        _icon.Visible = true;
    }

    private Forms.ToolStripMenuItem Add(string text, Action action)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        _menu.Items.Add(item);
        return item;
    }

    public void Show(TrayState state, string time, bool canRecord, string recordKeys, string pauseKeys)
    {
        if (state != TrayState.Ready && Environment.TickCount64 < _messageUntil)
        {
            // Takes away a message that is still on the screen: it would be in the video.
            _messageUntil = 0;
            _icon.Visible = false;
            _icon.Visible = true;
        }
        var icon = _icons[state];
        if (_icon.Icon != icon) _icon.Icon = icon;
        string text = state switch { TrayState.Recording => $"SteadyRec: recording, {time}", TrayState.Paused => $"SteadyRec: paused at {time}", _ => "SteadyRec" };
        if (_icon.Text != text) _icon.Text = text;
        _record.Text = state == TrayState.Ready ? "Record" : "Stop";
        _record.Enabled = canRecord;
        _record.ShortcutKeyDisplayString = recordKeys;
        _pause.Text = state == TrayState.Paused ? "Resume" : "Pause";
        _pause.Enabled = _switch.Enabled = state != TrayState.Ready;
        _pause.ShortcutKeyDisplayString = pauseKeys;
    }

    public void Say(string message, Action? onClick = null)
    {
        _onMessageClick = onClick;
        _messageUntil = Environment.TickCount64 + 10_000;
        _icon.ShowBalloonTip(5000, "SteadyRec", message, Forms.ToolTipIcon.None);
    }

    private static Icon Load(TrayState state)
    {
        using var stream = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{state.ToString().ToLowerInvariant()}.ico")).Stream;
        return new Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    public void Dispose()
    {
        _icon.Visible = false; // otherwise it stays until the pointer passes over it
        _icon.Dispose();
        _menu.Dispose();
        foreach (var icon in _icons.Values) icon.Dispose();
    }
}
