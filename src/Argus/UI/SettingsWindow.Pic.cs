using System;
using System.Windows;
using System.Windows.Controls;

namespace PresenceGuard
{
    internal sealed partial class SettingsWindow
    {
        private PicService? _picture;
        private readonly TextBlock _picCount = new() { FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _picHint = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = Theme.Br("#8B93A1") };

        /// <summary>Adds the "Authentication" card to the Guard tab (the method applies to Sentry too).</summary>
        public void AttachPicture(PicService service, Action enroll, Action test)
        {
            if (_picture != null) return;
            _picture = service;

            var seg = Seg("Method", new[] { "Face", "Picture", "Either" },
                () => (int)_c.AuthMethod, v => { _c.AuthMethod = (AuthMethod)v; RefreshPicture(); });

            var add = Btn("Enroll picture", "Accent");
            add.Click += (_, _) => { try { enroll(); } catch { } };
            var tst = Btn("Test picture", "Flat");
            tst.Margin = new Thickness(8, 0, 0, 0);
            tst.Click += (_, _) => { try { test(); } catch { } };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(add); row.Children.Add(tst);

            _refresh.Add(RefreshPicture);
            // before the last card (Activity)
            _guardBody.Children.Insert(Math.Max(0, _guardBody.Children.Count - 1),
                Card("Authentication", seg, _picHint, _picCount, row));
            Reload();
        }

        public void RefreshPicture()
        {
            try
            {
                if (_picture == null) return;
                int n = _picture.Auth.ReferenceCount;
                _picCount.Text = n == 0 ? "No picture enrolled" : $"Picture: {n} / {PicAuth.MaxViews} views";
                _picCount.Foreground = Theme.Br(n == 0 ? "#8B93A1" : "#34D399");
                _picHint.Text = _c.AuthMethod switch
                {
                    AuthMethod.Face => "Only your face counts.",
                    _ when n == 0 => "No picture yet, so face is still used until you enroll one.",
                    AuthMethod.Pic => "Guard: you have to show the picture at every check or the PC locks. \"Either\" is easier day to day.",
                    _ => "Face is tried first; if that fails, the RGB camera looks for your picture."
                };
            }
            catch { }
        }
    }
}
