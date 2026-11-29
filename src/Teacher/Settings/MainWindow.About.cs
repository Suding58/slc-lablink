using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private static readonly Geometry GitHubMark = Geometry.Parse(
        "M6.766 11.328c-2.063-.25-3.516-1.734-3.516-3.656 0-.781.281-1.625.75-2.188-.203-.515-.172-1.609.063-2.062.625-.078 1.468.25 1.968.703.594-.187 1.219-.281 1.985-.281.765 0 1.39.094 1.953.265.484-.437 1.344-.765 1.969-.687.218.422.25 1.515.046 2.047.5.593.766 1.39.766 2.203 0 1.922-1.453 3.375-3.547 3.64.531.344.89 1.094.89 1.954v1.625c0 .468.391.734.86.547C13.781 14.359 16 11.53 16 8.03 16 3.61 12.406 0 7.984 0 3.563 0 0 3.61 0 8.031a7.88 7.88 0 0 0 5.172 7.422c.422.156.828-.125.828-.547v-1.25c-.219.094-.5.156-.75.156-1.031 0-1.64-.562-2.078-1.609-.172-.422-.36-.672-.719-.719-.187-.015-.25-.093-.25-.187 0-.188.313-.328.625-.328.453 0 .844.281 1.25.86.313.452.64.655 1.031.655s.641-.14 1-.5c.266-.265.47-.5.657-.656");

    private Control AboutCard(Button openLog)
    {
        var mark = new Avalonia.Controls.Shapes.Path
        {
            Data = GitHubMark, Width = 18, Height = 18, Stretch = Stretch.Uniform, Fill = Paint(theme.Accent),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var github = theme.Action("GitHub · Suding58", mark);
        github.Click += (_, _) =>
        {
            try
            {
                using var opened = Process.Start(new ProcessStartInfo(ProductIdentity.DeveloperGitHub) { UseShellExecute = true });
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                ShowFeedback("เปิดลิงก์ผู้พัฒนาไม่สำเร็จ");
                Program.Journal.Write("developer_link_open_error", error: error);
            }
        };
        ToolTip.SetTip(github, ProductIdentity.DeveloperGitHub);
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { github, openLog } };
        var heading = Row(8, Icon("info-circle", theme.Accent, 21), theme.Text("เกี่ยวกับ SLC LabLink", 21, bold: true));
        var version = ProductIdentity.DisplayVersion(typeof(MainWindow).Assembly);
        return Box(theme.Surface, Column(8, heading, theme.Text($"{ProductIdentity.FullName} · v{version}", 14, theme.Muted),
            theme.Text($"ผู้พัฒนา · {ProductIdentity.Developer}", 16, bold: true), actions), 14, new Thickness(17), theme.Line);
    }
}
