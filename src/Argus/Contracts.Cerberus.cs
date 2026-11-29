// Contracts.Cerberus.cs  (Cerberus shared contract - DO NOT CHANGE)
// Extends Contracts.cs, same namespace. Part A (engine) implements, Part B (brain + UI) consumes.
// Events may fire on ANY thread; UI must marshal to its Dispatcher. Nothing here may throw to callers unless stated.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PresenceGuard
{
    // ====================== Cameras (IR and/or RGB) ======================
    public enum CamKind { Ir, Rgb }
    public enum CamSource { IrOnly, RgbOnly, Both }   // Both = open every camera that exists
    public enum CamHealth { Off, Ok, NotFound, AccessDenied, Busy, Error }

    // Gray8 is ALWAYS filled (Width*Height bytes, row-major). Bgr24 (Width*Height*3) is filled for Rgb frames only, null for Ir.
    public sealed record CamFrame(CamKind Kind, int Width, int Height, byte[] Gray8, byte[]? Bgr24, DateTime Utc);

    public interface ICameraHub : IDisposable
    {
        bool Running { get; }
        bool Available(CamKind kind);                 // a device of that kind was found
        CamHealth Health(CamKind kind);
        event Action<CamFrame>? Frame;                // throttled to ~fps per camera; any thread
        Task<bool> StartAsync(CamSource source, int fps, CancellationToken ct); // true if at least one camera opened. Never throws.
        void Stop();                                  // closes every camera (LED off). Idempotent.
    }

    // ====================== Subjects (what the cameras see) ======================
    public enum SubjectKind { Motion, Face }
    public enum Identity { NotApplicable, Owner, Unknown }   // Motion subjects are always NotApplicable. A face with no enrollment is Unknown.

    // X, Y are in SCREEN space as seen by a person sitting in front of the laptop looking at the screen:
    //   X: -1 = their far left, +1 = their far right.  Y: -1 = top, +1 = bottom.
    // The tracker MUST mirror the camera image's X so nobody downstream has to flip anything.
    // Size = subject width / frame width (0..1) - a rough distance cue. Confidence 0..1.
    public sealed record Subject(int Id, SubjectKind Kind, Identity Who, float X, float Y, float Size,
                                 bool LookingAtScreen, float Confidence, CamKind Source);

    // MotionLevel = fraction of background pixels that changed (0..1) over the latest analysed frame.
    public sealed record Observation(DateTime Utc, IReadOnlyList<Subject> Subjects, float MotionLevel);

    public interface ISubjectTracker : IDisposable
    {
        bool Running { get; }
        Observation? Latest { get; }
        event Action<Observation>? Observed;          // <= 10 Hz while Running, INCLUDING empty observations
        void Start(ICameraHub hub);                   // subscribes to hub.Frame
        void Stop();
    }

    // ====================== Enrollment per camera type ======================
    // Ir enrollment must keep using the existing face.dat so the user does not re-enroll. Rgb gets its own store.
    public interface IModalEnrollment
    {
        bool HasEnrollment(CamKind kind);
        IReadOnlyList<float[]> Templates(CamKind kind);
        Task<bool> EnrollAsync(CamKind kind, int targetSamples, IProgress<EnrollProgress> progress, CancellationToken ct);
        void Clear(CamKind kind);
    }

    // ====================== Incidents: recording + storage ======================
    public sealed record IncidentInfo(string Id, DateTime StartLocal, DateTime? EndLocal, string Reason,
                                      bool Pinned, int ClipCount, long Bytes, string Folder);
    public sealed record IncidentMarker(DateTime Utc, string Text);   // timeline notes e.g. "Unknown face, left side"

    public interface IIncidentRecorder : IDisposable
    {
        bool Recording { get; }
        string? CurrentId { get; }
        void Attach(ICameraHub hub);                  // begins the in-memory pre-roll ring buffer from hub.Frame
        string Start(string reason);                  // flushes pre-roll, starts writing one clip per camera. If already recording: returns current id.
        void Mark(string text);                       // timeline note (stored in the incident metadata)
        void Stop();                                  // finalises files + metadata, then applies retention
        event Action<IncidentInfo>? Started;
        event Action<IncidentInfo>? Ended;
    }

    public interface IIncidentStore
    {
        IReadOnlyList<IncidentInfo> List();           // newest first
        void SetPinned(string id, bool pinned);       // pinned sessions are never auto-deleted
        void Delete(string id);
        void DeleteAll(bool includePinned);
        string FolderOf(string id);
        IReadOnlyList<string> ClipsOf(string id);     // PLAYABLE file paths (decrypted temp copies when EncryptClips is on)
        IReadOnlyList<IncidentMarker> MarkersOf(string id);
        void ApplyRetention();                        // enforce MaxSessions / MaxTotalMB / MaxAgeDays; skip pinned + the live session
        void CleanTemp();                             // delete decrypted temp copies
        event Action? Changed;
    }

    // ====================== Config (stored separately from AppConfig, in sentry.json) ======================
    public enum ProtectMode { Off, Guard, Sentry }    // Guard = original Argus auto-lock behaviour. Sentry = watch + record, NO auto-lock.
    public enum EyeLayout { Center, Corner }

    public sealed class SentryConfig
    {
        public ProtectMode Mode { get; set; } = ProtectMode.Sentry;

        // arming
        public bool ArmOnLock { get; set; } = true;            // arm when the session locks
        public bool AutoArmWhenAway { get; set; } = true;      // arm when idle + presence sensor says absent
        public int AwayAfterSec { get; set; } = 30;
        public int WatchAfterUnlockSec { get; set; } = 120;    // keep watching for onlookers after the owner unlocks

        // cameras
        public CamSource Source { get; set; } = CamSource.Both;
        public int Fps { get; set; } = 8;

        // triggers (non-owner only; the owner never triggers anything)
        public bool TriggerOnMotion { get; set; } = true;
        public float MotionThreshold { get; set; } = 0.02f;    // fraction of changed pixels
        public bool TriggerOnAnyFace { get; set; } = true;
        public bool TriggerOnUnknownFace { get; set; } = true;
        public bool TriggerOnLookingAtScreen { get; set; } = true;
        public bool TriggerOnInputWhileAway { get; set; } = true;

        // recording
        public int PreRollSec { get; set; } = 5;
        public int PostRollSec { get; set; } = 15;
        public int MaxSessionMinutes { get; set; } = 15;
        public bool EncryptClips { get; set; } = true;         // DPAPI-wrapped key, current Windows user only

        // retention (auto delete)
        public int MaxSessions { get; set; } = 10;             // 0 = unlimited
        public int MaxTotalMB { get; set; } = 2048;            // 0 = unlimited
        public int MaxAgeDays { get; set; } = 30;              // 0 = unlimited
        public bool ApplyRetentionOnStart { get; set; } = true;

        // escalation (default off: Sentry never locks on its own)
        public bool LockOnIntruder { get; set; } = false;
        public int LockAfterIntruderSec { get; set; } = 10;

        // watching eye overlay
        public bool ShowEye { get; set; } = true;
        public EyeLayout EyeLayout { get; set; } = EyeLayout.Center;
        public int EyeScrimPercent { get; set; } = 45;         // dark dim behind the eye, 0..90
        public int EyeOpacityPercent { get; set; } = 85;
        public bool EyeFollowsSubject { get; set; } = true;
        public bool EyeAllMonitors { get; set; } = false;     // false = primary monitor only
        public bool EyeShowRecDot { get; set; } = true;
    }

    public interface ISentryConfigStore
    {
        SentryConfig Current { get; }
        void Save(SentryConfig cfg);                  // persists + raises Changed
        event Action? Changed;
    }

    // ====================== Brain (Part B) ======================
    public enum SentryState { Disarmed, Armed, Alert, Recording, CameraProblem }
    public interface ISentryBrain : IDisposable
    {
        SentryState State { get; }
        string StatusText { get; }                    // e.g. "Armed - watching", "Recording: unknown face"
        event Action<SentryState>? StateChanged;
        void Start();
        void Stop();
        void Arm();                                   // manual
        void Disarm();                                // manual
    }

    // ====================== Concrete classes Part A MUST provide (Part B's Program.cs wiring calls these) ======================
    //   new JsonSentryConfigStore()                                                          : ISentryConfigStore
    //   new CameraHub(IIrCamera ir, ISentryConfigStore cfg, IActivityLog log)                : ICameraHub
    //   new ModalEnrollment(IFaceEngine engine, IIrCamera ir, IActivityLog log)              : IModalEnrollment
    //   new SubjectTracker(IFaceEngine engine, IModalEnrollment enroll,
    //                      ISentryConfigStore cfg, IActivityLog log)                         : ISubjectTracker
    //   new IncidentStore(ISentryConfigStore cfg, IActivityLog log)                          : IIncidentStore
    //   new IncidentRecorder(IncidentStore store, ISentryConfigStore cfg, IActivityLog log)  : IIncidentRecorder
    // Concrete classes Part B MUST provide:
    //   new SentryBrain(ICameraHub hub, ISubjectTracker tracker, IIncidentRecorder rec, IIncidentStore store,
    //                   IPresenceSensor presence, ISentryConfigStore cfg, IActivityLog log,
    //                   Action<SentryState,Observation?> onVisual)                           : ISentryBrain
    //   (onVisual feeds the eye overlay; Observation may be null)
}
