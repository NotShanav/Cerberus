using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PresenceGuard
{
    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            using var mutex = new Mutex(true, @"Local\Cerberus.Single", out bool createdNew);
            if (!createdNew) return; // already running: exit quietly

            var log = new ActivityLog();
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };

            app.DispatcherUnhandledException += (_, e) =>
            {
                log.Add(LogKind.Error, "UI error: " + e.Exception.Message);
                e.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                log.Add(LogKind.Error, "Unhandled: " + (e.ExceptionObject as Exception)?.Message);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.Add(LogKind.Error, "Task error: " + e.Exception.GetBaseException().Message);
                e.SetObserved();
            };

            TrayHost? tray = null;
            IPresenceSensor? presence = null;
            GuardController? guard = null;
            SentryBrain? brain = null;
            WatchingEye? eye = null;
            CameraHub? hub = null;
            SubjectTracker? tracker = null;
            IncidentStore? incStore = null;
            IncidentRecorder? rec = null;
            PicService? picture = null;
            bool exiting = false;

            Action exitApp = () =>
            {
                if (exiting) return;
                exiting = true;
                try { picture?.Dispose(); } catch { }                     // cancels a running picture check
                try { brain?.Stop(); } catch { }                         // stops tracker + cameras (LED off)
                try { guard?.Stop(); } catch { }
                try { if (rec != null && rec.Recording) rec.Stop(); } catch { }   // finalise the clip before we go
                try { tray?.Dispose(); } catch { }
                try { eye?.Dispose(); } catch { }
                try { brain?.Dispose(); } catch { }
                try { tracker?.Dispose(); } catch { }
                try { rec?.Dispose(); } catch { }
                try { hub?.Dispose(); } catch { }
                try { incStore?.CleanTemp(); } catch { }                 // delete decrypted temp copies
                try { presence?.Dispose(); } catch { }
                try { app.Shutdown(); } catch { }
            };

            try
            {
                IrCamera.Diag = m => log.Add(LogKind.Info, m);
                FaceEngine.Diag = m => log.Add(LogKind.Info, m);
                var cfg = new JsonConfigStore();
                ISentryConfigStore sCfg = new JsonSentryConfigStore();
                var modelsDir = Path.Combine(AppContext.BaseDirectory, "models");
                IIrCamera cam = new IrCamera();
                IFaceEngine engine = new FaceEngine(modelsDir);
                IEnrollmentStore store = new DpapiEnrollmentStore();
                IEnrollmentService enroll = new EnrollmentService(cam, engine, store);
                presence = new PresenceSensor();
                ILockAnimation anim = new SealOverlay();

                // ---- Cerberus engine (Part A) + brain/eye (Part B)
                IModalEnrollment modal = new ModalEnrollment(engine, cam, log);
                hub = new CameraHub(cam, sCfg, log);
                tracker = new SubjectTracker(engine, modal, sCfg, log);
                incStore = new IncidentStore(sCfg, log);
                rec = new IncidentRecorder(incStore, sCfg, log);
                eye = new WatchingEye(sCfg, log);
                brain = new SentryBrain(hub, tracker, rec, incStore, presence, sCfg, log, eye.OnVisual);

                guard = new GuardController(cam, engine, store, presence, anim, cfg, log);
                tray = new TrayHost(guard, cfg, log, enroll, store, brain, eye, sCfg, incStore, rec, modal, exitApp);

                // ---- picture authentication: one PicAuth for guard, sentry and UI
                picture = new PicService(new PicAuth(), cam, () => cfg.Current.AuthMethod, log);
                guard.UsePicture(picture);
                brain.UsePicture(picture);
                tray.Picture = picture;

                // Guard = original Argus behaviour (hub stopped). Sentry = guard held off, brain active. Off = both idle.
                var g = guard;
                Action applyMode = () => { try { g.SetExternalCameraOwner(sCfg.Current.Mode != ProtectMode.Guard); } catch { } };
                applyMode();

                log.Add(LogKind.Info, "Cerberus started");
                tray.Show();
                brain.Start();                       // subscribes to sCfg.Changed first, so it stops the hub before the guard resumes
                sCfg.Changed += applyMode;
                guard.Start();

                if (sCfg.Current.ApplyRetentionOnStart)
                {
                    var st = incStore;
                    Task.Run(() => { try { st.ApplyRetention(); } catch (Exception ex) { log.Add(LogKind.Warning, "Retention: " + ex.Message); } });
                }
            }
            catch (Exception ex)
            {
                log.Add(LogKind.Error, "Startup failed: " + ex.Message);
                exitApp();
                return;
            }

            app.Run();
            try { mutex.ReleaseMutex(); } catch { }
        }
    }
}
