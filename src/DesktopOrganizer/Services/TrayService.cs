using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using Application = System.Windows.Application;

namespace DesktopOrganizer.Services;

internal sealed class TrayService : IDisposable
{
    private NotifyIcon? _icon;
    private Icon? _ownedIcon;
    private ModernMenuItem? _embedItem;

    public event Action? LeftClickToggle;
    public event Action? ShowClicked;
    public event Action? SettingsClicked;
    public event Action? ExitClicked;
    public event Action<bool>? ExperimentalEmbedToggled;

    public void Initialize(bool experimentalEmbedEnabled)
    {
        _ownedIcon = LoadAppIcon();

        var menu = new ModernContextMenu();

        // ── 标题区 ──
        menu.Items.Add(new ModernMenuItem("桌面整理工具")
        {
            IsHeader = true,
            Enabled = false,
            Size = new Size(248, 36),
        });

        // ── 功能菜单 ──
        menu.Items.Add(CreateItem(
            "显示面板",
            DrawShowIcon(),
            (_, _) => InvokeOnUi(() => ShowClicked?.Invoke())));

        menu.Items.Add(CreateItem(
            "设置...",
            DrawSettingsIcon(),
            (_, _) => InvokeOnUi(() => SettingsClicked?.Invoke())));

        // ── 分隔线 ──
        menu.Items.Add(new ModernMenuSeparator());

        // ── 实验功能 ──
        _embedItem = new ModernMenuItem("嵌入任务栏", DrawEmbedIcon())
        {
            Checked = experimentalEmbedEnabled,
            CheckOnClick = true,
            Hint = "实验",
        };
        _embedItem.Click += (_, _) =>
        {
            var enabled = _embedItem.Checked;
            InvokeOnUi(() => ExperimentalEmbedToggled?.Invoke(enabled));
        };
        menu.Items.Add(_embedItem);

        // ── 分隔线 ──
        menu.Items.Add(new ModernMenuSeparator());

        // ── 退出 ──
        var exitItem = CreateItem(
            "退出",
            DrawExitIcon(),
            (_, _) => InvokeOnUi(() => ExitClicked?.Invoke()));
        exitItem.Danger = true;
        menu.Items.Add(exitItem);

        _icon = new NotifyIcon
        {
            Text = "桌面整理工具",
            Icon = _ownedIcon,
            Visible = true,
            ContextMenuStrip = menu,
        };

        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                InvokeOnUi(() => LeftClickToggle?.Invoke());
            }
        };
    }

    public void SetExperimentalChecked(bool enabled)
    {
        if (_embedItem is not null)
        {
            _embedItem.Checked = enabled;
        }
    }

    // ── 辅助方法 ──────────────────────────────────────────────

    private static ModernMenuItem CreateItem(string text, Image icon, EventHandler onClick)
    {
        var item = new ModernMenuItem(text, icon);
        item.Click += onClick;
        return item;
    }

    private static void InvokeOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    private static Icon LoadAppIcon()
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-v2.ico");
        if (File.Exists(icoPath))
        {
            return new Icon(icoPath);
        }

        return (Icon)SystemIcons.Information.Clone();
    }

    // ── 图标绘制（纯 GDI+，无需外部资源）─────────────────────

    private static Bitmap DrawShowIcon()
    {
        var bmp = new Bitmap(20, 20);
        using var g = Graphics.FromImage(bmp);
        DrawIcon(g, pen =>
        {
            // 显示器形状
            pen.Color = Color.FromArgb(0x50, 0x50, 0x50);
            pen.Width = 1.5f;
            g.DrawRectangle(pen, 2.5f, 2.5f, 12, 9);   // 屏幕
            g.DrawLine(pen, 8.5f, 11.5f, 8.5f, 15.5f); // 支架
            g.DrawLine(pen, 4.5f, 15.5f, 12.5f, 15.5f); // 底座
            // 屏幕内部高亮
            using var fillBrush = new SolidBrush(Color.FromArgb(30, 0x50, 0x50, 0x50));
            g.FillRectangle(fillBrush, 3.5f, 3.5f, 10, 7);
        });
        return bmp;
    }

    private static Bitmap DrawSettingsIcon()
    {
        var bmp = new Bitmap(20, 20);
        using var g = Graphics.FromImage(bmp);
        DrawIcon(g, pen =>
        {
            pen.Color = Color.FromArgb(0x50, 0x50, 0x50);
            pen.Width = 1.5f;
            var cx = 10f;
            var cy = 10f;
            // 齿轮外圈
            g.DrawEllipse(pen, cx - 5, cy - 5, 10, 10);
            // 齿轮内圈
            g.DrawEllipse(pen, cx - 2, cy - 2, 4, 4);
            // 齿轮齿
            for (int i = 0; i < 8; i++)
            {
                var angle = i * Math.PI / 4;
                var x1 = cx + (float)(6.5 * Math.Cos(angle));
                var y1 = cy + (float)(6.5 * Math.Sin(angle));
                var x2 = cx + (float)(4.5 * Math.Cos(angle));
                var y2 = cy + (float)(4.5 * Math.Sin(angle));
                g.DrawLine(pen, x1, y1, x2, y2);
            }
        });
        return bmp;
    }

    private static Bitmap DrawEmbedIcon()
    {
        var bmp = new Bitmap(20, 20);
        using var g = Graphics.FromImage(bmp);
        DrawIcon(g, pen =>
        {
            pen.Color = Color.FromArgb(0x50, 0x50, 0x50);
            pen.Width = 1.5f;
            // 图钉形状
            g.DrawLine(pen, 10, 3, 10, 14);         // 针
            g.DrawLine(pen, 7, 5, 13, 5);           // 头部横线
            g.DrawLine(pen, 7, 14, 13, 14);         // 底部
            g.DrawLine(pen, 13, 14, 13, 17);        // 右侧
            g.DrawLine(pen, 7, 14, 7, 17);          // 左侧
            g.DrawLine(pen, 7, 17, 13, 17);         // 底座底边
            // 针尖
            g.DrawLine(pen, 10, 3, 9, 1.5f);
            g.DrawLine(pen, 10, 3, 11, 1.5f);
        });
        return bmp;
    }

    private static Bitmap DrawExitIcon()
    {
        var bmp = new Bitmap(20, 20);
        using var g = Graphics.FromImage(bmp);
        DrawIcon(g, pen =>
        {
            pen.Color = Color.FromArgb(0xC0, 0x40, 0x40); // 退出用微红色调
            pen.Width = 1.5f;
            // 门 + 箭头
            g.DrawRectangle(pen, 8, 3, 8, 13);     // 门板
            g.DrawLine(pen, 5, 9.5f, 11, 9.5f);    // 箭头横线
            g.DrawLine(pen, 8, 7f, 5, 9.5f);       // 箭头上斜
            g.DrawLine(pen, 8, 12f, 5, 9.5f);      // 箭头下斜
            // 门轴
            g.DrawLine(pen, 16, 3, 16, 16);
        });
        return bmp;
    }

    private static void DrawIcon(Graphics g, Action<Pen> draw)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.Clear(Color.Transparent);
        using var pen = new Pen(Color.Black, 1.5f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        draw(pen);
    }

    // ── 资源释放 ──────────────────────────────────────────────

    public void Dispose()
    {
        if (_icon is not null)
        {
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
        }

        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }
}

