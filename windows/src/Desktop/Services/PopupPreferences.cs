using System;
using System.IO;

namespace PhoneBridge.Desktop.Services
{
    public enum PopupCorner { TopLeft, TopRight, BottomLeft, BottomRight }
    public enum PopupSkin { White, Black }

    public sealed class PopupPreferences
    {
        private readonly string _path;
        public PopupCorner Corner { get; private set; }
        public PopupSkin Skin { get; private set; }
        public event EventHandler Changed;

        internal PopupPreferences(string path)
        {
            _path = path;
            Corner = PopupCorner.BottomRight;
            Skin = PopupSkin.White;
            try
            {
                var values = File.ReadAllLines(path);
                PopupCorner corner;
                PopupSkin skin;
                if (values.Length > 0 && Enum.TryParse(values[0], out corner) && Enum.IsDefined(typeof(PopupCorner), corner))
                    Corner = corner;
                if (values.Length > 1 && Enum.TryParse(values[1], out skin) && Enum.IsDefined(typeof(PopupSkin), skin))
                    Skin = skin;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public PopupPreferences() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneBridge", "popup-settings.txt")) { }

        internal void Save(PopupCorner corner, PopupSkin skin)
        {
            if (corner == Corner && skin == Skin) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, new[] { corner.ToString(), skin.ToString() });
                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            Corner = corner;
            Skin = skin;
            if (Changed != null) Changed(this, EventArgs.Empty);
        }
    }
}
