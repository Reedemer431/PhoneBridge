using System;
using System.Drawing;
using System.Windows.Forms;

internal static class WindowsIndependentEditor
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        using (var window = new Form { Text = "PhoneBridge transfer test editor", TopMost = true })
        using (var text = new TextBox { Multiline = true, Dock = DockStyle.Fill, MaxLength = 0 })
        {
            window.StartPosition = FormStartPosition.Manual;
            var screen = Screen.PrimaryScreen;
            if (args.Length > 0 && args[0] == "full")
            {
                window.FormBorderStyle = FormBorderStyle.None;
                window.Bounds = screen.Bounds;
            }
            else window.Bounds = new Rectangle(screen.WorkingArea.Left + 30, screen.WorkingArea.Top + 30, 500, 300);
            window.Controls.Add(text);
            window.Shown += (sender, args) =>
            {
                window.Activate();
                text.Focus();
                var pointer = text.PointToScreen(new Point(12, 12));
                Console.WriteLine("{0} {1} {2} {3}", window.Handle.ToInt64(), text.Handle.ToInt64(), pointer.X, pointer.Y);
            };
            Application.Run(window);
        }
    }
}
