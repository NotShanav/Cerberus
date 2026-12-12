using System;

namespace PresenceGuard
{
    public sealed partial class TrayHost
    {
        private PictureWindow? _picWin;

        /// <summary>Set by Program before Show().</summary>
        public PicService? Picture { get; set; }

        private SettingsWindow WithPicture(SettingsWindow w)
        {
            var p = Picture;
            if (p != null) Safe(() => w.AttachPicture(p, () => OpenPicture(false), () => OpenPicture(true)));
            return w;
        }

        private void OpenPicture(bool test)
        {
            var p = Picture;
            if (p == null) return;
            if (_picWin != null)
            {
                _picWin.Activate();
                if (test) _picWin.StartTest();
                return;
            }
            if (_rgbWin != null) { _rgbWin.Activate(); return; }   // one RGB user at a time

            _brain.Disarm();   // as for face enrollment: the sentry must not record or disarm underneath the window
            var w = new PictureWindow(p, test);
            _picWin = w;
            w.Closed += (_, _) => { _picWin = null; _win?.RefreshPicture(); Refresh(); };
            w.Show();
            w.Activate();
        }
    }
}
