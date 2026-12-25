using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;


// Visuals: scenes, note-to-box choreography and per-frame motion (owned by the visuals side).
//
// INTENSITY: Inten(bar) (0..1) is the arc of the whole show - a handful of windows in the intro, growing
// through the riff and verse, chaos in the choruses, near-silence in the breakdown, then absolute chaos
// for the final chorus and outro. It sets how many boxes may be up (Cap), which notes get a box (Gate),
// how hard everything hits (AMP) and when the title bars flash.
//
// REAL boxes: where the music is sparse (intro, breakdown) boxes are really created on their notes, so
// the system's open animation plays (and they close with the system's close animation).
//
// The show runs on a POOL of real message boxes. They are created invisibly (layered, alpha 0) during
// the lead-in and recycled for the whole song: "a new error pops up" = a hidden box is placed, given a
// fresh title and icon, raised, and made opaque exactly on its note. No window is created on the beat.
//
// Moving windows is expensive: Windows serialises SetWindowPos system-wide (on this kind of machine
// roughly 500 moves per second in total, all processes together). So motion here is CHOREOGRAPHED IN
// STEPS on the beat grid - boxes jump on beats / 8ths / 16ths instead of gliding - and a per-frame move
// budget keeps the system queue short, so reveals stay on time. Cheap effects (icons, alpha, captions,
// FlashWindow) carry most of the per-beat energy.
static partial class App
{
    // =================================================================== ICONS
    // Any icon can be shown: the box's icon is a static control (item 20) that gets STM_SETICON.
    const int XE = 0, WARN = 1, INFO = 2, QUES = 3, XE2 = 4, WARN2 = 5, CHECK = 6, CHECK2 = 7, MNOTE = 8, NOTEDOC = 9,
        BINF = 10, BINE = 11, FLOWER = 12, STAR = 13, GLOBE = 14, NOENT = 15, SUNO = 16, SUNF = 17, PLAY = 18, REFRESH = 19,
        LOCK = 20, SHX = 21, SHOK = 22, SHW = 23, DVD = 24, CD = 25, CDR = 26, CDROM = 27, CDMUS = 28, CDMUS2 = 29,
        CHIP = 30, TREE = 31, POWER = 32, CLOCK = 33, SPK = 34, VOL0 = 35, VOL1 = 36, VOL2 = 37, VOL3 = 38, VOLX = 39,
        VOLM = 40, HEADP = 41, MIC = 42, SPK2 = 43, IE = 44, BUTTERFLY = 45, HOUSE = 46, KEY = 47, USB = 48, PRINTER = 49,
        PIN = 50, CLOUD = 51, MUSFOLD = 52, NICONS = 53;
    static readonly string[] ICOSRC = {
        "imageres:98", "imageres:84", "imageres:81", "imageres:99", "imageres:1402", "imageres:1403", "imageres:1405", "imageres:1400", "imageres:1026", "imageres:131",
        "imageres:54", "imageres:55", "imageres:83", "imageres:1024", "imageres:25", "imageres:1027", "imageres:5411", "imageres:5412", "imageres:5341", "imageres:1401",
        "imageres:1304", "imageres:105", "imageres:106", "imageres:107", "imageres:56", "imageres:61", "imageres:62", "imageres:63", "imageres:85", "imageres:137",
        "imageres:34", "shell32:42", "shell32:28", "shell32:21", "shell32:277", "SndVolSSO:121", "SndVolSSO:122", "SndVolSSO:123", "SndVolSSO:124", "SndVolSSO:125",
        "SndVolSSO:120", "mmres:3011", "mmres:3014", "mmres:3004", "shell32:512", "shell32:239", "shell32:259", "imageres:82", "shell32:16746", "imageres:26",
        "imageres:5100", "imageres:1404", "imageres:108" };
    static readonly IntPtr[] IC = new IntPtr[NICONS];

    // the trail heroes flip through these, one per melody note (the trail becomes a flip-book)
    static readonly int[] HERO_SEQ = { XE, WARN, INFO, CHECK, QUES, SHW, SHX, SHOK, NOENT, STAR, GLOBE, LOCK };
    static readonly int[] DISCS = { CD, CDR, CDROM, DVD, CDMUS, CDMUS2 };
    static readonly int[] SCRAMBLE = { XE, WARN, INFO, QUES, XE2, WARN2, CHECK, MNOTE, BINF, FLOWER, STAR, GLOBE, NOENT, LOCK, SHX,
        SHW, DVD, CHIP, TREE, POWER, CLOCK, SPK2, IE, BUTTERFLY, HOUSE, KEY, USB, PRINTER, PIN, CLOUD, HEADP, MIC };

    static void LoadIcons()
    {
        int sz = Native.GetSystemMetrics(11 /*SM_CXICON*/);
        if (sz <= 0) sz = 32;
        Dictionary<string, IntPtr> mods = new Dictionary<string, IntPtr>();
        for (int i = 0; i < NICONS; i++)
        {
            try
            {
                string[] p = ICOSRC[i].Split(':');
                IntPtr m;
                if (!mods.TryGetValue(p[0], out m))
                {
                    m = Native.LoadLibraryEx(Path.Combine(Environment.SystemDirectory, p[0] + ".dll"), IntPtr.Zero, 0x22 /*AS_DATAFILE|AS_IMAGE_RESOURCE*/);
                    mods[p[0]] = m;
                }
                if (m != IntPtr.Zero) IC[i] = Native.LoadImage(m, new IntPtr(int.Parse(p[1])), 1 /*IMAGE_ICON*/, sz, sz, 0x8000 /*LR_SHARED*/);
            }
            catch { }
        }
        int[] stockFor = { IDI_HAND, IDI_EXCLAMATION, IDI_ASTERISK, IDI_QUESTION };
        for (int i = 0; i < NICONS; i++)
            if (IC[i] == IntPtr.Zero)
                IC[i] = Native.LoadImage(IntPtr.Zero, new IntPtr(stockFor[i % 4]), 1, sz, sz, 0x8000);
    }

    // =================================================================== POOL
    const int POOL = 96;
    const int MOVE_BUDGET = 4;       // non-urgent window moves per frame (~100 frames/s)
    static readonly List<Box> freeList = new List<Box>();
    static double PARKX, PARKY;
    static string[] LONGMSG;
    // box modes
    const int M_NEW = -1, M_IDLE = 0, M_STILL = 1, M_BOUNCE = 2, M_STOMP = 3, M_FALL = 4, M_PETAL = 5, M_BLOOM = 6, M_CONV = 7,
        M_SPIRAL = 8, M_GLITCH = 9, M_LIGHT = 10, M_HERO = 11, M_TRAIL = 12, M_EQ = 13, M_CASC = 14, M_SPARK = 15, M_CENTER = 16,
        M_CRUMBLE = 17, M_POP = 18, M_DRIFT = 19, M_CONF = 20, M_RUN = 21, M_EQPEAK = 22, M_KARAOKE = 23, M_ZOOM = 24, M_LONELY = 25;

    static readonly string[] JMSGS = {
        "初音ミク has stopped working.", "千本桜　夜ニ紛レ。", "致命的な桜エラー (0x00000039)",
        "ミク39.exe は応答していません。", "悪霊退散　ICBM ", "その光線銃で打ち抜いて　！！",
        "千本桜.exe — 致命的なエラーが発生しました。", "磊々落々　反戦国家 ", "嘆ク唄モ 聞コエナイヨ",
        "夜桜.mid を開けません。", "その閃光弾を打ち上げろ ！！", "初音ミク.sys の読み込みに失敗しました。",
        "ボーカロイドが検出されました。", "桜の花びらバッファがオーバーフローしました。", "応答なし",
        "さあ光線銃を撃ちまくれ ！！", "ツインテール.dll でページ違反が発生しました。", "千本桜 is not responding.",
    };
    // the inside of the box: button captions by dialog id (1 OK, 2 Cancel, 4 Retry, 6 Yes, 7 No)
    static readonly string[][] BTNS = {
        new string[] { "1", "千本桜", "2", "悪霊退散", "4", "もう一回", "6", "はい", "7", "いいえ" },
        new string[] { "1", "ミク", "2", "39", "4", "はつね", "6", "初音", "7", "桜" },
        new string[] { "1", "OK", "2", "Cancel", "4", "&Retry", "6", "&Yes", "7", "&No" },
    };
    static string RndText() { return R01() < 0.35 ? JMSGS[rnd.Next(JMSGS.Length)] : MSGS[rnd.Next(MSGS.Length)]; }

    static void NewPoolBox() { boxes.Add(MakePoolBox()); }
    static readonly Random poolRnd = new Random(Environment.TickCount ^ 0x5bd1e995);   // MakePoolBox also runs on the prefill thread
    static Box MakePoolBox()
    {
        Box b = new Box();
        b.mode = M_NEW; b.x = PARKX; b.y = PARKY; b.t0 = 1e9; b.ph = poolRnd.NextDouble();
        b.cap = CAPS[poolRnd.Next(CAPS.Length)];
        b.text = LONGMSG[poolRnd.Next(LONGMSG.Length)];
        b.style = STYLES[poolRnd.Next(STYLES.Length)];
        b.icon = new int[] { IDI_HAND, IDI_HAND, IDI_HAND, IDI_EXCLAMATION, IDI_ASTERISK }[poolRnd.Next(5)];
        b.Start();
        return b;
    }

    // Called by Main before the song is rendered: start creating the pool on a helper thread (the boxes
    // are invisible and don't take the focus). Animate takes them over when the music starts.
    static readonly List<Box> prebuilt = new List<Box>();
    static volatile bool poolHandedOver;
    static Thread prefillThread;
    static void StartPool()
    {
        if (prefillThread != null) return;
        LoadIcons();
        PARKX = X0 - 2400; PARKY = Y0 + SH / 2.0;
        List<string> lm = new List<string>();
        foreach (string m in MSGS) if (m.Length >= 30) lm.Add(m);
        foreach (string m in JMSGS) if (m.Length >= 14) lm.Add(m);
        LONGMSG = lm.ToArray();
        prefillThread = new Thread(delegate ()
        {
            List<Box> mine = new List<Box>();
            while (!poolHandedOver)
            {
                int making = 0, live = 0;
                foreach (Box b in mine) { if (b.dead) continue; live++; if (b.hwnd == IntPtr.Zero) making++; }
                if (live < POOL && making < 8)
                {
                    Box b = MakePoolBox();
                    mine.Add(b);
                    lock (prebuilt) prebuilt.Add(b);
                }
                else Thread.Sleep(10);
            }
        });
        prefillThread.IsBackground = true;
        prefillThread.Start();
    }

    // keep the pool topped up, creating at most `par` boxes at a time; returns how many are ready
    static int PoolFill(int par)
    {
        int live = 0, making = 0, ready = 0;
        for (int i = boxes.Count - 1; i >= 0; i--)
        {
            Box b = boxes[i];
            if (b.dead) { boxes.RemoveAt(i); freeList.Remove(b); continue; }
            if (b.real || (b.closing && !b.inUse)) continue;   // a closing (disposed) box is replaced at once
            live++;
            if (b.hwnd == IntPtr.Zero) making++;
            else
            {
                ready++;
                if (b.mode == M_NEW) { b.mode = M_IDLE; b.pubX = (int)(PARKX - b.W / 2); b.pubY = (int)(PARKY - b.H / 2); freeList.Add(b); }
            }
        }
        while (live < POOL && making < par) { NewPoolBox(); live++; making++; }
        return ready;
    }

    // "Pop up" a box: take a hidden one, place it, and have it appear at song time `at`.
    static Box Take(int mode, double x, double y, double at, int scene, int ico)
    {
        Box b = null;
        while (freeList.Count > 0)
        {
            Box f = freeList[0];
            freeList.RemoveAt(0);
            if (f.Ready && !f.inUse) { b = f; break; }
        }
        if (b == null)
        {   // pool exhausted: recycle something already on its way out, else the oldest box
            Box best = null;
            double bs = double.MaxValue;
            foreach (Box o in boxes)
            {
                if (!o.inUse || o.prot || !o.Ready || o.real || o.dispose) continue;
                double sc = o.z - ((o.mode == M_FALL || o.mode == M_CRUMBLE || o.rel > 0) ? 1e12 : 0);
                if (sc < bs) { bs = sc; best = o; }
            }
            if (best == null) return new Box();   // nothing at all: a dummy that is never shown
            b = best;
            b.SetAlpha(0);
        }
        b.inUse = true; b.mode = mode; b.scene = scene; b.prot = false; b.shown = false; b.t0 = at; b.z = ++zc;
        b.roll = false; b.wantFocus = false; b.dispose = false;
        b.x = b.sx = b.tx = x; b.y = b.sy = b.ty = y;
        b.vx = b.vy = b.a = b.b = b.c = 0; b.lit = -99; b.rel = -1; b.gx = b.gy = 0; b.ico = ico; b.revealLogged = false;
        b.cap = CAPS[rnd.Next(CAPS.Length)];
        b.SetCaption(b.cap);
        if (ico >= 0) b.SetIcon(IC[ico]);
        b.Raise();
        Publish(b, 0, 0);
        errCount++; liveN++;
        return b;
    }

    // A box that is really created on its note (the system's open animation plays). Its thread starts
    // now (AHEAD of the note) and calls MessageBoxIndirectW at at - creation latency - SHOWLAT.
    static Box TakeReal(int mode, double x, double y, double at, int scene, int ico) { return TakeReal(mode, x, y, at, scene, ico, null, null); }
    static Box TakeReal(int mode, double x, double y, double at, int scene, int ico, string cap, string text)
    {
        Box b = new Box();
        b.real = true; b.inUse = true; b.mode = mode; b.scene = scene; b.t0 = at; b.z = ++zc;
        b.x = b.sx = b.tx = x; b.y = b.sy = b.ty = y; b.ico = ico; b.ph = R01(); b.lit = -99;
        b.cap = cap ?? CAPS[rnd.Next(CAPS.Length)];
        b.text = text ?? RndText();
        b.style = STYLES[rnd.Next(STYLES.Length)];
        b.icon = IDI_HAND;
        if (ico >= 0) b.SetIcon(IC[ico]);   // applied in the creation hook, before the box is first painted
        b.goAt = at - Box.CreateLat - 0.7 * Box.CreateDev - Box.SHOWLAT;   // a little early rather than late: the fade-in takes ~100 ms
        b.Start();
        boxes.Add(b);
        errCount++; liveN++;
        return b;
    }

    static void Publish(Box b, int ox, int oy)
    {
        b.pubX = (int)(b.x - b.CW / 2) + ox; b.pubY = (int)(b.y - b.CH / 2) + oy;
        b.Move(ox, oy);
    }

    // NATIVE CLOSE. A box that is on screen when it is done with leaves with the system's own close
    // animation — that is how boxes leave most of the time. Real (and disposable) boxes really close
    // (WM_CLOSE). A pool box is hidden with ShowWindow(SW_HIDE) instead: a dialog closing is exactly
    // that (EndDialog hides it, then destroys it), so DWM plays the same animation, but the window
    // survives and goes back to the pool (shown again at alpha 0 once the animation is over). Destroying
    // and re-creating pool boxes costs far too much in the dense parts (measured: reveals 150 ms late).
    // A budget of closes per quarter second (lower when the system is busy) keeps the DWM load sane;
    // past it, a box simply vanishes as before.
    static double closeWin0; static int closeN, nativeCloses, recycled, refusedVis;
    static readonly List<Box> hiding = new List<Box>();
    static void HideClose(Box b)
    {
        b.inUse = false; b.prot = false; b.shown = false; b.rel = -1; b.mode = M_IDLE; b.roll = false; b.wantFocus = false;
        b.Show(0 /*SW_HIDE: the close animation*/);
        b.hideT = T;
        hiding.Add(b);
        nativeCloses++;
    }
    // close a box with the system animation right now, whatever the budget (a "close all" moment)
    static void CloseNow(Box b)
    {
        if (!b.inUse) return;
        if (b.real || b.dispose || !b.shown || b.AlphaWanted < 60 || b.hwnd == IntPtr.Zero || noCloseDbg) { Release(b); return; }
        HideClose(b);
    }
    // after the close animation: invisible again, shown (at alpha 0), back to the pool
    static void Unhide()
    {
        for (int i = hiding.Count - 1; i >= 0; i--)
        {
            Box b = hiding[i];
            if (b.dead || b.closing) { hiding.RemoveAt(i); continue; }
            if (T - b.hideT < 0.3) continue;
            hiding.RemoveAt(i);
            if (b.inUse) continue;
            b.Resize(0, 0);
            b.SetAlpha(0);
            b.SetFlash(false);
            if (b.textMod) { b.SetText(b.text); b.textMod = false; }
            b.Show(8 /*SW_SHOWNA*/);
            freeList.Add(b);
        }
    }
    static bool CanCloseNative(Box b) { return CanCloseNative(b, true); }
    static bool CanCloseNative(Box b, bool count)
    {
        if (noCloseDbg || !b.shown || b.AlphaWanted < 60 || TV < b.t0 || b.hwnd == IntPtr.Zero) return false;   // nothing to animate
        if (b.x < X0 - b.W / 2 || b.x > X0 + SW + b.W / 2 || b.y < Y0 - b.H / 2 || b.y > Y0 + SH + b.H / 2) return false;   // off screen
        if (T - closeWin0 > 0.25) { closeWin0 = T; closeN = 0; }
        int budget = LAT > 0.06 ? 2 : LAT > 0.04 ? 3 : LAT > 0.025 ? 6 : 10;   // per quarter second
        if (closeN >= budget || freeList.Count < 4) { if (count) refusedVis++; return false; }
        closeN++;
        return true;
    }

    // done with a box: close it for real (see above), or back to the pool — invisible at once, parked
    // off-screen later, when the move budget allows
    static void Release(Box b)
    {
        if (!b.inUse) return;
        // real boxes, and pool boxes that were minimized / maximized / frozen ..., always really close
        if (b.real || b.dispose) { b.inUse = false; b.prot = false; b.Close(); nativeCloses++; return; }
        if (CanCloseNative(b)) { HideClose(b); return; }
        recycled++;
        b.inUse = false; b.prot = false; b.shown = false; b.rel = -1; b.mode = M_IDLE; b.roll = false; b.wantFocus = false;
        b.Resize(0, 0);
        b.SetAlpha(0);
        b.SetFlash(false);
        if (b.textMod) { b.SetText(b.text); b.textMod = false; }
        freeList.Add(b);
    }

    // fade out over `dur` seconds, then go back to the pool
    static void Retire(Box b, double dur)
    {
        if (!b.inUse) return;
        if (b.rel < 0 || b.rel > T + dur) { b.rel = T + dur; b.fadeDur = Math.Max(0.01, dur); }
    }

    static void SetText(Box b, string s) { b.SetText(s); b.textMod = true; }
    // retire by rolling up to just the title bar (2 resizes), then close / back to the pool
    static void Roll(Box b, double dur) { Retire(b, dur); b.roll = true; }

    // =================================================================== DIAGONAL RUNS
    // The classic error-message spam: each new box opens a step down-and-across from the last one, all with
    // the same title, icon and text; the run bounces off the screen edges. The newest box takes the focus.
    class RunSt
    {
        public double x, y, dx, dy;
        public string cap, text;
        public int ico, max, btn = -1;
        public readonly List<Box> list = new List<Box>();
        public readonly List<long> zs = new List<long>();
    }
    static readonly List<RunSt> runs = new List<RunSt>();
    static RunSt NewRun(double x, double y, double dx, double dy, int ico, int max)
    {
        RunSt r = new RunSt();
        r.x = x - dx; r.y = y - dy; r.dx = dx; r.dy = dy; r.ico = ico; r.max = max;
        r.cap = CAPS[rnd.Next(CAPS.Length)]; r.text = RndText();
        runs.Add(r);
        return r;
    }
    static Box RunStep(RunSt r, double at, int scene, bool real, bool focus)
    {
        r.x += r.dx; r.y += r.dy;
        if (r.x < X0 + 200 || r.x > X0 + SW - 200) { r.dx = -r.dx; r.x += 2 * r.dx; }
        if (r.y < Y0 + 110 || r.y > Y0 + SH - 110) { r.dy = -r.dy; r.y += 2 * r.dy; }
        Box b;
        if (real) b = TakeReal(M_RUN, r.x, r.y, at, scene, r.ico, r.cap, r.text);
        else { b = Take(M_RUN, r.x, r.y, at, scene, r.ico); b.cap = r.cap; b.SetCaption(r.cap); SetText(b, r.text); }
        if (r.btn >= 0) { b.SetButtons(BTNS[r.btn]); if (!real) b.dispose = true; }
        b.wantFocus = focus;
        r.list.Add(b); r.zs.Add(b.z);
        while (r.list.Count > r.max) { if (Alive(r.list[0], r.zs[0])) Roll(r.list[0], 0.12); r.list.RemoveAt(0); r.zs.RemoveAt(0); }
        return b;
    }
    static void EndRun(RunSt r, double dur)
    {
        for (int i = 0; i < r.list.Count; i++) if (Alive(r.list[i], r.zs[i])) Roll(r.list[i], dur);
        r.list.Clear(); r.zs.Clear();
        runs.Remove(r);
    }

    // a reference to a pooled box that notices when the box has been recycled for something else
    static bool Alive(Box b, long z) { return b != null && b.inUse && b.z == z; }

    // =================================================================== SHOW
    // Requests go out this much early. It adapts to the measured reveal latency (how long a box takes to
    // act on a request: a few ms normally, more while the system is busy creating windows).
    static double LAT = 0.015;
    static double TV, CV;            // "visual" song time / 16th column
    static double kickT = -9, snareT = -9, joltT = -9;
    static int snSide = 1, kickN, snareN, lastEnvF = -1, rot, cascSnare;
    static double crashIconUntil = -9;
    static long hero1Z, hero2Z;
    static int heroIco, heroNotes;
    static readonly List<Box> cascList = new List<Box>(), glitchList = new List<Box>(), stompList = new List<Box>();
    static readonly List<long> cascZ = new List<long>(), glitchZ = new List<long>(), stompZ = new List<long>();
    static readonly double[] sliceOff = new double[8];
    static long[] bloomZ = new long[40];
    static Box bloomCenter;
    static readonly int[] EQV = { 0, 1, 2, 3, 5 };
    static int eqCol0, convCol0, bloomRevBeat, liveN;
    static readonly bool noFocusDbg = Array.IndexOf(Environment.GetCommandLineArgs(), "/nofocus") >= 0;
    static readonly bool noCloseDbg = Array.IndexOf(Environment.GetCommandLineArgs(), "/noclose") >= 0;
    static double INT, AMP = 1, stabT = -9;
    static int stabN;
    static readonly Queue<double> stabs = new Queue<double>();

    // =================================================================== SCENES & INTENSITY
    const int S_STOMP = 0, S_HOOK = 1, S_TRAIL = 2, S_PETAL = 3, S_CONV = 4, S_BLOOM = 5, S_EQ = 6, S_CASC = 7, S_VORTEX = 8,
        S_GLITCH = 9, S_QUIET = 10, S_LIGHT = 11, S_CHAOS = 12;
    // scene start bars and scene types (a type can recur: the three pre-choruses all converge)
    static readonly int[] SCB = { BAR_STOMP, BAR_RIFF, BAR_RIFF2, BAR_VERSE, BAR_PRE, BAR_CHORUS, BAR_INTER, BAR_VERSE2,
                                  BAR_PRE2, BAR_CHORUS2, BAR_TRANS, BAR_PRE3, BAR_QUIET, BAR_FINAL, BAR_OUTRO };
    static readonly int[] SCT = { S_STOMP, S_HOOK, S_TRAIL, S_PETAL, S_CONV, S_BLOOM, S_EQ, S_CASC,
                                  S_CONV, S_VORTEX, S_GLITCH, S_CONV, S_QUIET, S_LIGHT, S_CHAOS };
    static int CurType { get { return curScene < 0 ? -1 : SCT[curScene]; } }
    static int SceneEndBar(int s) { return s + 1 < SCB.Length ? SCB[s + 1] : BAR_END; }
    // the last beat of these bars stutters: the two halves of the screen answer each other on 32nds
    static readonly int[] STUTTERBARS = { 95, 111, 135, BAR_END - 2 };

    // intensity arc: per section (start bar, value at its start, value at its end), linear in between
    static readonly double[] INTS = {
        BAR_STOMP, 0.03, 0.10,   BAR_RIFF, 0.12, 0.32,   BAR_RIFF2, 0.36, 0.50,   BAR_VERSE, 0.48, 0.56,
        BAR_PRE, 0.60, 0.80,     BAR_CHORUS, 0.85, 0.92, BAR_INTER, 0.74, 0.78,   BAR_VERSE2, 0.76, 0.82,
        BAR_PRE2, 0.84, 0.94,    BAR_CHORUS2, 0.95, 0.98, BAR_TRANS, 0.92, 1.0,  BAR_PRE3, 0.88, 0.96,
        BAR_QUIET, 0.10, 0.25,   BAR_FINAL, 1.0, 1.0 };
    static double Inten(double bar)
    {
        int n = INTS.Length / 3;
        for (int k = n - 1; k >= 0; k--)
            if (bar >= INTS[3 * k] || k == 0)
            {
                double b0 = INTS[3 * k], b1 = k + 1 < n ? INTS[3 * k + 3] : BAR_END;
                double u = Math.Max(0, Math.Min(1, (bar - b0) / (b1 - b0)));
                return INTS[3 * k + 1] + (INTS[3 * k + 2] - INTS[3 * k + 1]) * u;
            }
        return 1;
    }
    // how many boxes may be up at once at intensity i (5 in the intro ... the whole pool)
    static int Cap(double i) { return (int)Math.Min(POOL, 3 + 93 * Math.Pow(i, 1.3)); }
    static bool Room(int c) { return liveN < Cap(Inten(c / 16.0)); }
    // does this note get a box? deterministic per note, probability p
    static bool Gate(int q, double p) { return Hash(evC[q] * 131 + evP[q], 977) + 0.5 < p; }
    // sparse parts: boxes are created for real (the system's open animation plays)
    static bool RealBar(double bar) { return bar < 8 || (bar >= BAR_QUIET && bar < BAR_FINAL); }

    static void Animate(byte[] wav, bool useLoader)
    {
        SoundPlayer player = new SoundPlayer(new MemoryStream(wav));
        player.Load();
        StartPool();   // no-op if Main already started it
        poolHandedOver = true;
        prefillThread.Join(2000);
        lock (prebuilt) { boxes.AddRange(prebuilt); prebuilt.Clear(); }
        Log("boxes created before the music started: " + boxes.Count);
        if (clockOffset > 0 || useLoader)
        {   // seeking (testing) or behind the loading dialog: fill the pool before starting
            Stopwatch w = Stopwatch.StartNew();
            int got = 0;
            while ((got = PoolFill(20)) < POOL - 4 && w.Elapsed.TotalSeconds < 10) Thread.Sleep(15);
            Log("prefill " + got + " boxes in " + w.Elapsed.TotalSeconds.ToString("F1") + " s");
        }
        // Finish the entire intro before starting either audio or the animation clock.
        IntPtr[] introWindows = useLoader ? RunIntro() : null;
        if (!mute) player.Play();
        clock.Start();
        if (debugLog) try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "senbonzakura_clock.txt"), DateTime.UtcNow.Ticks + "," + (clockOffset - LEADIN).ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch { }
        double last = 0;
        int frame = 0;
        while (true)
        {
            double now = clock.Elapsed.TotalSeconds, dt = now - last;
            last = now;
            if (dt <= 0 || dt > 0.1) dt = 0.016;
            T = now + clockOffset - LEADIN;
            if (introWindows != null && T >= BAR_RIFF * 16 * COL - 0.05)
            {
                foreach (IntPtr h in introWindows)
                    if (TD.IsWindow(h)) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                introWindows = null;
            }
            CC = T / COL;
            Box.Latency += (0.012 - Box.Latency) * 0.004;   // forget an old busy spell (e.g. the tape stop before the quiet part)
            LAT = Math.Max(0.008, Math.Min(0.08, Box.Latency + 0.005));
            TV = T + LAT; CV = TV / COL;
            double bp = CC / 4 - Math.Floor(CC / 4);
            PULSE = Math.Exp(-bp * 5);
            KICK = EnvAt(0); SNARE = EnvAt(1);
            long e0 = visSw.ElapsedTicks;
            Onsets();
            // while boxes are being created for real, the pool fills slowly so it doesn't delay them
            // (and not at all while one is waiting to be created: window creation is serialised system-wide)
            bool realPending = false;
            foreach (Box rb in boxes) if (rb.real && rb.hwnd == IntPtr.Zero && !rb.closing && !rb.dead) { realPending = true; break; }
            Unhide();
            if (!realPending) PoolFill(RealBar(Math.Max(0, CV) / 16) ? 1 : 4);
            INT = Inten(Math.Max(0, CV) / 16);
            AMP = 0.45 + 0.75 * INT;
            liveN = InUse();

            if (finaleAt < 0)
            {
                // scene state is prepared a second early so that boxes can be placed ahead of time
                int ps = SceneOf((CC + 1.0 / COL) / 16);
                while (prepScene < ps) SceneInit(++prepScene);
                while (evI < NEV && evC[evI] * COL <= T + AHEAD)
                {
                    int s = SceneOf(evC[evI] / 16.0);
                    while (prepScene < s) SceneInit(++prepScene);
                    OnEvent(evI, s);
                    evI++;
                }
                if (CV >= 0 && SceneOf(CV / 16) > curScene) SceneEnter(SceneOf(CV / 16));
                int cb = (int)Math.Floor(CV / 16);
                if (CV >= 0 && cb != lastCrash && CV - cb * 16 < 1 && Array.IndexOf(CRASHBARS, cb) >= 0) { lastCrash = cb; Crash(); }
                if (CC >= LASTCOL + 6) Finale();
            }
            else if (T > finaleAt + 2.2) break;
            dbgEv += visSw.ElapsedTicks - e0;

            long u0 = visSw.ElapsedTicks;
            Update(dt, frame++);
            dbgUpd += visSw.ElapsedTicks - u0;
            DebugStats(dt);
            Thread.Sleep(10);
        }
        foreach (Box b in boxes) b.Close();
        // centre the final box on the work area (left alone, Windows parks it in a corner here)
        IntPtr fh = IntPtr.Zero;
        Native.HookProc fp = null;
        fp = delegate (int code, IntPtr w, IntPtr l)
        {
            if (code == 5 /*HCBT_ACTIVATE*/)
            {
                Native.RECT rc;
                Native.GetWindowRect(w, out rc);
                Native.SetWindowPos(w, IntPtr.Zero, X0 + (SW - (rc.R - rc.L)) / 2, Y0 + (SH - (rc.B - rc.T)) / 2, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOZORDER);
                Native.SetDlgItemText(w, 4, "もう一回 (&R)");
                Native.SetDlgItemText(w, 2, "キャンセル");
                Native.UnhookWindowsHookEx(fh);
                return IntPtr.Zero;
            }
            return Native.CallNextHookEx(fh, code, w, l);
        };
        fh = Native.SetWindowsHookEx(5, fp, IntPtr.Zero, Native.GetCurrentThreadId());
        int r = Native.MessageBoxW(IntPtr.Zero,
            "千本桜.exe has performed an illegal operation and will be shut down.\n\n" + errCount +
            " error messages were displayed.\n\nIf the problem persists, click もう一回.",
            "千本桜.exe", 5 /*RETRYCANCEL*/ | 0x10 /*ICONERROR*/ | 0x100 /*DEFBUTTON2: Enter = Cancel*/ | 0x40000 | 0x10000);
        GC.KeepAlive(fp);
        if (r == 4 /*IDRETRY*/)
        {
            try { Process.Start(Process.GetCurrentProcess().MainModule.FileName, mute ? "/auto /mute" : ""); } catch { }
        }
        Native.PostThreadMessage(mainTid, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    static void Log(string s)
    {
        if (debugLog) try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "senbonzakura_error.txt"), s + "\r\n"); } catch { }
    }

    // kick / snare hits, read (slightly ahead) from the audio's own loudness envelopes
    static void Onsets()
    {
        int f1 = (int)((TV + LEADIN) * ENVHZ);
        if (lastEnvF < 0 || f1 < lastEnvF || f1 - lastEnvF > 50) lastEnvF = f1 - 1;
        for (int f = Math.Max(1, lastEnvF + 1); f <= f1; f++)
        {
            if (env[0] != null && f < env[0].Length && env[0][f] > env[0][f - 1] + 0.12f) { kickT = f / (double)ENVHZ - LEADIN; kickN++; }
            if (env[1] != null && f < env[1].Length && env[1][f] > env[1][f - 1] + 0.12f)
            {
                snareT = f / (double)ENVHZ - LEADIN; snareN++; snSide = -snSide;
                for (int i = 0; i < sliceOff.Length; i++) sliceOff[i] = (R01() - 0.5) * 180;
            }
        }
        lastEnvF = f1;
    }

    // two-position "hits": a box jumps on the hit and comes back a moment later (2 window moves per hit)
    static double Thump(double kb) { double th = TV - kickT; return th >= 0 && th < 0.09 ? -kb * AMP : 0; }
    static double Shove(double sb) { double th = TV - snareT; return th >= 0 && th < 0.08 ? snSide * sb * AMP : 0; }
    static bool SnareOn(double len) { double th = TV - snareT; return th >= 0 && th < len; }
    static bool KickOn(double len) { double th = TV - kickT; return th >= 0 && th < len; }
    static double Hash(long a, long b) { long h = (a * 73856093L) ^ (b * 19349663L); h ^= h >> 13; h *= 0x5bd1e995L; h ^= h >> 15; return ((h & 0xFFFF) / 65535.0) - 0.5; }

    static void Crash()
    {
        crashIconUntil = TV + 4 * COL;
        joltT = TV;
    }


    static int RndIcon()
    {
        double r = rnd.NextDouble();
        return r < 0.66 ? IDI_HAND : r < 0.82 ? IDI_EXCLAMATION : r < 0.93 ? IDI_ASTERISK : IDI_QUESTION;
    }

    static double R01() { return rnd.NextDouble(); }
    static double CX { get { return X0 + SW / 2.0; } }
    static double CY { get { return Y0 + SH / 2.0; } }

    static int SceneOf(double bar)
    {
        for (int k = SCB.Length - 1; k >= 0; k--) if (bar >= SCB[k]) return k;
        return 0;
    }

    static double SceneTime(int s) { return SCB[s] * 16 * COL; }

    // Everything still up from earlier scenes goes: the newest boxes fall (or, on a drop, are blown
    // outwards); the rest crumble - a short drop while fading - which costs only a couple of moves each.
    static void CollapseAll(double power, int keepScene, bool blast)
    {
        List<Box> vis = new List<Box>();
        foreach (Box b in boxes)
        {
            if (!b.inUse || (keepScene >= 0 && b.scene >= keepScene)) continue;
            if (!b.shown || b.rel > 0 || b.mode == M_FALL || b.mode == M_CRUMBLE) { if (b.mode != M_FALL) Release(b); continue; }
            vis.Add(b);
        }
        vis.Sort(delegate (Box p, Box q) { return q.z.CompareTo(p.z); });
        for (int i = 0; i < vis.Count; i++)
        {
            Box b = vis[i];
            b.prot = false; b.sx = b.x; b.sy = b.y; b.t0 = TV;
            // on a drop a dozen boxes are blown away; everything else closes at once, natively, on the downbeat
            if (i >= 12 || !blast) { CloseNow(b); continue; }
            b.mode = M_FALL; b.lit = -1;
            if (blast)
            {
                double dx = b.x - CX, dy = b.y - CY, d = Math.Sqrt(dx * dx + dy * dy) + 1;
                double sp = (1500 + R01() * 900) * power;
                b.vx = dx / d * sp; b.vy = dy / d * sp - 250;
            }
            else
            {
                b.vx = (b.x - CX) * (0.6 + R01()) * power;
                b.vy = -250 - R01() * 650 * power;
            }
        }
    }

    // scene-local state for the newer effects
    static RunSt hookA, hookB, eqRun, fillRun;
    static readonly RunSt[] chaosRuns = new RunSt[4];
    static int hookN, chaosK, fillBar = -1, eqFocusBeat = -1, glitchFocusN = -1;
    static bool hookMin, chaosMin, chaosRestore;
    static Box karaoke, zoomBox, lonely;
    static long karaokeZ, zoomZ, lonelyZ;
    // the karaoke box types these out, one character per 16th (original text, the title and a couple of
    // very short fragments)
    static readonly string[] KARAOKE = {
        "♪ 千本桜 ♪", "百戦錬磨の見た目は将校", "千本桜 夜ニ紛レ …", "此処は宴鋼の檻",
        "その断頭台で見下ろして ", "東奔西走なんのその ", "君ノ声モ …", "青藍の空 遥か彼方 " };
    const string MARQUEE = "♪ 千本桜 ― 初音ミク ― KuroUsa-P ― Windows Error Orchestra ― ";

    // the stop-time beat before a chorus (drums out, only the pickup notes): everything already up blacks out
    static bool StopTime(int bar, double inBar) { return inBar >= 12 && (bar == BAR_CHORUS - 1 || bar == BAR_CHORUS2 - 1 || bar == BAR_FINAL - 1); }

    // called ~1 s before a scene starts: set up its state and any boxes it needs up front
    static void SceneInit(int s)
    {
        if (s + 1 < SCB.Length && T > SceneTime(s + 1)) return;   // skipped by /seek
        double at = SceneTime(s);
        switch (SCT[s])
        {
            case S_STOMP: stabs.Clear(); break;
            case S_HOOK:
                hookA = NewRun(X0 + 230, Y0 + 120, 32, 32, XE, 24); hookA.btn = 0;
                hookB = null; hookN = 0; hookMin = false;
                break;
            case S_TRAIL: InitHeroes(at, s); break;
            case S_PETAL: // the karaoke box: a marquee title, its message typed out in rhythm, its button pressed on the beat
                karaoke = Take(M_KARAOKE, CX, Y0 + 150, at, s, MNOTE);
                karaoke.prot = true; karaoke.dispose = true; karaokeZ = karaoke.z;
                karaoke.SetButtons(BTNS[0]); SetText(karaoke, "♪");
                break;
            case S_CHAOS:
                InitHeroes(at, s);
                stompList.Clear(); stompZ.Clear(); glitchList.Clear(); glitchZ.Clear(); chaosK = 0; chaosMin = chaosRestore = false;
                {   // four staircases, one from each corner
                    int[] icos = { XE, WARN, INFO, QUES };
                    for (int k = 0; k < 4; k++)
                    {
                        bool right = k % 2 == 1, bottom = k >= 2;
                        chaosRuns[k] = NewRun(right ? X0 + SW - 230 : X0 + 230, bottom ? Y0 + SH - 130 : Y0 + 130,
                                              right ? -32 : 32, bottom ? -30 : 30, icos[k], 13);
                    }
                }
                break;
            case S_CONV: convCol0 = SCB[s] * 16; break;
            case S_BLOOM:
                bloomK = 0; bloomSlots = new Box[40]; bloomZ = new long[40];
                bloomRevBeat = (SCB[s] + 8) * 4;   // the flower turns back at the half-chorus crash
                bloomCenter = Take(M_CENTER, CX, CY, at, s, TREE); bloomCenter.prot = true;
                bloomCenter.cap = "千本桜.exe"; bloomCenter.SetCaption(bloomCenter.cap);
                SetText(bloomCenter, "千本桜 is not responding.");
                break;
            case S_EQ: // EQUALIZER: one box per voice whose HEIGHT is the level, with a peak-hold box riding on top
                {
                    string[] names = { "Critical Stop.wav (kick)", "Recycle.wav (snare)", "Navigation Start.wav (hat)",
                                       "Critical Stop.wav (bass)", "Windows Ding.wav (melody)" };
                    int[] icos = { XE, BINF, IE, SPK2, MNOTE };
                    eqCol0 = SCB[s] * 16;
                    gridC = 5; gridR = 1;
                    grid = new Box[10];
                    for (int cx = 0; cx < gridC; cx++)
                    {
                        Box b = Take(M_EQ, EqX(cx), Y0 + SH - 120, at, s, icos[cx]);
                        b.gx = cx; b.prot = true; b.c = cx; b.ph = icos[cx];
                        SetText(b, names[cx]);
                        grid[cx] = b;
                        Box pk = Take(M_EQPEAK, EqX(cx), Y0 + SH - 400, at, s, icos[cx]);
                        pk.gx = cx; pk.prot = true; pk.c = cx; pk.ph = icos[cx]; pk.b = 0;
                        SetText(pk, "Peak level exceeded.");
                        grid[5 + cx] = pk;
                    }
                    eqRun = NewRun(X0 + 230, Y0 + 120, 34, 26, NOTEDOC, 12);
                }
                break;
            case S_CASC: cascK = 0; cascCol = 0; cascList.Clear(); cascZ.Clear(); break;
            case S_VORTEX: spiralK = 0; break;
            case S_GLITCH: glitchList.Clear(); glitchZ.Clear(); break;
            case S_QUIET: // one lonely box in the middle that will stop responding
                lonely = TakeReal(M_LONELY, CX, CY - 40, at, s, INFO, "千本桜.exe", "初音ミク is waiting to reach your voice…");
                lonely.prot = true; lonelyZ = lonely.z;
                break;
            case S_LIGHT: // LIGHTBOARD: 4 beats x 5 pitch rows, lit by the notes, swept by a playhead
                {
                    gridC = 4; gridR = 5;
                    grid = new Box[gridC * gridR];
                    for (int cx = 0; cx < gridC; cx++)
                        for (int ry = 0; ry < gridR; ry++)
                        {
                            Box b = Take(M_LIGHT, X0 + (cx + 0.5) * SW / gridC, Y0 + (ry + 0.5) * SH / gridR, at, s, SUNO);
                            b.gx = cx; b.gy = ry; b.prot = true;
                            grid[cx * gridR + ry] = b;
                        }
                    // the key change: one box zooms (maximizes) to fill the screen on the downbeat
                    zoomBox = Take(M_ZOOM, CX, CY, at - 0.2, s, STAR);
                    zoomBox.prot = true; zoomBox.dispose = true; zoomZ = zoomBox.z; zoomBox.a = 0;
                    zoomBox.cap = "千本桜.exe"; zoomBox.SetCaption(zoomBox.cap);
                    SetText(zoomBox, "初音ミク ― 千本桜\n\nキー変更: E minor ♪");
                    zoomBox.SetButtons(BTNS[0]);
                }
                break;
        }
    }

    // two mirrored heroes (the trail scene, and again in the outro chaos)
    static void InitHeroes(double at, int s)
    {
        hero1 = Take(M_HERO, X0 + SW * 0.25, Y0 + SH * 0.3, at, s, XE); hero1.prot = true; hero1.vx = 640; hero1.vy = 450;
        hero2 = Take(M_HERO, X0 + SW * 0.75, Y0 + SH * 0.3, at, s, XE); hero2.prot = true;
        hero2.cap = hero1.cap; hero2.SetCaption(hero1.cap);
        hero1Z = hero1.z; hero2Z = hero2.z;
        heroLX = heroLY = -9999; heroIco = 0; heroNotes = 0;
        SetText(hero1, "An unknown error has occurred."); SetText(hero2, "An unknown error has occurred.");
        hero1.SetButtons(BTNS[1]); hero2.SetButtons(BTNS[1]); hero1.dispose = hero2.dispose = true;
    }

    static double EqX(double cx) { return X0 + (cx + 0.5) * SW / gridC; }

    // called exactly when a scene starts
    static void SceneEnter(int s)
    {
        int ty = SCT[s];
        bool drop = ty == S_BLOOM || ty == S_VORTEX || ty == S_LIGHT || ty == S_CHAOS;
        if (ty == S_QUIET)
        {   // after the tape stop: the "reboot" clears the screen at once
            foreach (Box b in boxes) if (b.inUse && b.scene < s) Release(b);
        }
        else CollapseAll(drop ? 1.0 : 1.3, s, drop);
        if (fillRun != null) { EndRun(fillRun, 0.1); fillRun = null; }
        curScene = s; sceneT0 = T;
        joltT = TV;
    }

    // chorus fills: the last bar of every four, each note adds a step to a staircase from one of the corners
    static void Fill(int c, double at, int scene)
    {
        int bar = c / 16;
        if (fillBar != bar || fillRun == null)
        {
            if (fillRun != null) EndRun(fillRun, 0.1);
            int k = (bar / 4) % 4;
            bool right = k % 2 == 1, bottom = k >= 2;
            fillRun = NewRun(right ? X0 + SW - 230 : X0 + 230, bottom ? Y0 + SH - 130 : Y0 + 130, right ? -36 : 36, bottom ? -30 : 30,
                             k == 0 ? XE : k == 1 ? WARN2 : k == 2 ? XE2 : WARN, 16);
            fillBar = bar;
        }
        RunStep(fillRun, at, scene, false, true);
    }

    // ------------------------------------------------------------------ note → box
    static void OnEvent(int q, int scene)
    {
        int c = evC[q], p = evP[q];
        char r = evR[q];
        double at = c * COL;
        double inten = Inten(c / 16.0);
        int bar = c / 16, rc = c - SCB[scene] * 16;
        int ty = SCT[scene];
        Box b;
        // chorus fills (last bar of every four in the choruses)
        if ((ty == S_BLOOM || ty == S_VORTEX || ty == S_LIGHT) && (rc / 16) % 4 == 3 && (r == 'L' || Gate(q, 0.45)) && c < LASTCOL - 8)
            Fill(c, at, scene);
        switch (ty)
        {
            case S_STOMP: // INTRO — the piano's 3-3-2 stabs: a few windows really open, one per stab, climbing with the pitch
                if (r != 'L') break;
                stabs.Enqueue(at);
                if (c % 16 != 0 && !Gate(q, inten * 6)) break;
                {
                    double u = Math.Max(0, Math.Min(1, (p - 62) / 19.0));
                    double x = X0 + SW * (0.1 + 0.8 * (c % 16) / 15.0) + (bar % 2) * 40;
                    double y = Y0 + SH * (0.8 - 0.6 * u) + ((bar * 37) % 3 - 1) * 50;
                    b = TakeReal(M_POP, x, y, at, scene, bar == 3 ? XE2 : XE);
                    b.gx = bar; b.wantFocus = true;
                    b.SetButtons(BTNS[0]);
                }
                break;
            case S_HOOK: // RIFF — the classic: a diagonal staircase of identical errors, one per note (really opened at first)
                if (r != 'L' || (c % 16 != 0 && !Gate(q, 0.15 + 1.6 * inten)) || !Room(c)) break;
                if (bar < 8) RunStep(hookA, at, scene, true, true);
                else
                {
                    if (hookB == null) { hookB = NewRun(X0 + SW - 230, Y0 + 120, -32, 32, WARN, 22); hookA.btn = -1; }
                    RunStep((hookN++ % 2 == 0) ? hookA : hookB, at, scene, false, true);   // call and response
                }
                break;
            case S_TRAIL: // the heroes swerve on every note and flip to the next icon
            case S_CHAOS:
                if (r == 'L' && Alive(hero1, hero1Z))
                {
                    double a = (0.25 + R01() * 0.55) * (R01() < 0.5 ? -1 : 1), vx = hero1.vx, vy = hero1.vy;
                    hero1.vx = vx * Math.Cos(a) - vy * Math.Sin(a); hero1.vy = vx * Math.Sin(a) + vy * Math.Cos(a);
                    hero1.lit = at;
                    heroIco = HERO_SEQ[heroNotes % HERO_SEQ.Length];
                    if (++heroNotes % 4 == 0 && Alive(hero2, hero2Z))
                    {
                        string cp = CAPS[rnd.Next(CAPS.Length)];
                        hero1.cap = hero2.cap = cp; hero1.SetCaption(cp); hero2.SetCaption(cp);
                    }
                    if (ty == S_TRAIL && Alive(hero2, hero2Z)) (heroNotes % 2 == 0 ? hero1 : hero2).wantFocus = true;   // the focus answers back and forth
                }
                if (ty != S_CHAOS) break;
                // CHAOS — four staircases from the corners take the notes in turn; the bass glitches boxes in; a few stomps
                if (r == 'L')
                {
                    RunStep(chaosRuns[chaosK++ % 4], at, scene, false, true);
                    if (c % 8 == 0)
                    {
                        int lane = (int)(R01() * 7);
                        b = Take(M_STOMP, X0 + SW * (0.08 + lane * 0.14) + (R01() - 0.5) * 80, Y0 - 200, at - 0.2, scene, WARN);
                        b.c = at; b.ty = Y0 + SH * (0.15 + R01() * 0.7); b.gx = lane;
                        stompList.Add(b); stompZ.Add(b.z);
                        while (stompList.Count > 10) { if (Alive(stompList[0], stompZ[0])) Roll(stompList[0], 0.1); stompList.RemoveAt(0); stompZ.RemoveAt(0); }
                    }
                }
                else if (r == 'B' && c % 2 == 0)
                {
                    double gxp = X0 + 200 + Math.Round(R01() * (SW - 400) / 96) * 96, gyp = Y0 + 110 + Math.Round(R01() * (SH - 220) / 64) * 64;
                    b = Take(M_GLITCH, gxp, gyp, at, scene, SCRAMBLE[rnd.Next(SCRAMBLE.Length)]);
                    glitchList.Add(b); glitchZ.Add(b.z);
                    while (glitchList.Count > 12) { if (Alive(glitchList[0], glitchZ[0])) Retire(glitchList[0], 0.05); glitchList.RemoveAt(0); glitchZ.RemoveAt(0); }
                }
                break;
            case S_PETAL: // VERSE — sakura boxes tick down the screen on the 8ths (the karaoke box sings in the middle)
                if (r == 'H' || !Gate(q, 0.35 + inten) || !Room(c)) break;
                b = Take(M_PETAL, X0 + SW * (0.05 + R01() * 0.9), Y0 + 60 + R01() * 140, at, scene, R01() < 0.8 ? FLOWER : TREE);
                b.tx = b.x; b.vy = 190 + R01() * 110; b.a = 50 + R01() * 110; b.b = 0.9 + R01() * 1.2; b.c = R01() * 6.28;
                break;
            case S_CONV: // PRE-CHORUS — a ring that ratchets inwards on every beat; the icons escalate towards the drop
                if (r != 'L' && !Gate(q, inten - 0.25)) break;
                if (!Room(c)) break;
                {
                    int rb = rc / 16;
                    int ico = rb < 2 ? INFO : rb < 4 ? QUES : rb < 6 ? WARN : XE;
                    b = Take(M_CONV, CX, CY, at, scene, ico);
                    b.a = R01() * 2 * Math.PI; b.c = c;
                    if (r == 'L') { b.gy = 1; b.vx = evD[q] * COL; }   // melody boxes grow while their note is held
                    ConvPlace(b, c);
                }
                break;
            case S_BLOOM: // CHORUS 1 — each note grows a petal of a five-petal flower that ratchets round on the beat
                if (r == 'L' || Gate(q, inten - 0.3))
                {
                    int k = bloomK++ % 40;
                    if (Alive(bloomSlots[k], bloomZ[k])) bloomSlots[k].lit = at;   // the old petal leaves as the new one appears
                    int row = (k / 5) % 8;
                    b = Take(M_BLOOM, CX, CY, at, scene, row == 3 || row == 4 ? STAR : FLOWER);
                    b.prot = true;
                    BloomPlace(b, k);
                    b.gx = k % 5;
                    BloomPos(b, at, 0.33);
                    Publish(b, 0, 0);
                    bloomSlots[k] = b; bloomZ[k] = b.z;
                    if (r == 'L' && (rc / 16) % 4 != 3) b.wantFocus = true;
                }
                break;
            case S_EQ: // INTERLUDE — the equalizer is driven by the audio envelopes in Update; the riff runs a staircase over it
                if (r == 'L' && Gate(q, 0.55) && eqRun != null) RunStep(eqRun, at, scene, false, false);
                break;
            case S_CASC: // VERSE 2 — Windows' own "Cascade windows", one per note; they are Recycle Bins
                if (r != 'L') break;
                {
                    int lc = Math.Max(4, (SH - 260) / 34);
                    double y = (cascCol % 2 == 0) ? Y0 + 110 + cascK * 34 : Y0 + 110 + (lc - cascK) * 34;
                    double x = X0 + 200 + cascCol * 300 + cascK * 30;
                    if (x > X0 + SW - 200) { cascCol = 0; cascK = 0; x = X0 + 200; y = Y0 + 110; }
                    b = Take(M_CASC, x, y, at, scene, BINE);
                    b.wantFocus = true;
                    cascList.Add(b); cascZ.Add(b.z);
                    if (++cascK > lc) { cascK = 0; cascCol++; }
                    while (cascList.Count > 40) { if (Alive(cascList[0], cascZ[0])) Roll(cascList[0], 0.12); cascList.RemoveAt(0); cascZ.RemoveAt(0); }
                }
                break;
            case S_VORTEX: // CHORUS 2 — a two-armed galaxy of spinning discs
                if (r == 'H' && !Gate(q, inten - 0.5)) break;
                b = Take(M_SPIRAL, CX, CY, at, scene, CD);
                b.a = (spiralK % 2) * Math.PI + spiralK * 0.11; b.gx = spiralK; spiralK++;
                if (r == 'L' && (rc / 16) % 4 != 3) b.wantFocus = true;
                break;
            case S_GLITCH: // BUILD + BRIDGE — glitching, tearing boxes; from bar 104 the bass notes glitch in too
                if (r == 'L' || (r == 'B' && bar >= 104 && c % 2 == 0))
                {
                    double gxp = X0 + 200 + Math.Round(R01() * (SW - 400) / 96) * 96, gyp = Y0 + 110 + Math.Round(R01() * (SH - 220) / 64) * 64;
                    b = Take(M_GLITCH, gxp, gyp, at, scene, SCRAMBLE[rnd.Next(SCRAMBLE.Length)]);
                    glitchList.Add(b); glitchZ.Add(b.z);
                    while (glitchList.Count > 44) { if (Alive(glitchList[0], glitchZ[0])) Retire(glitchList[0], 0.05); glitchList.RemoveAt(0); glitchZ.RemoveAt(0); }
                }
                if (c % 32 == 0 && r == 'L') glitchUntil = at + COL * 2;
                break;
            case S_QUIET: // BREAKDOWN — the melody alone: a few windows really open, drift down, and close again
                if (r != 'L' || (c % 16 != 0 && !Gate(q, 0.25 + inten))) break;
                {
                    double x = X0 + SW * (0.5 + 0.8 * Hash(c, 7)), y = Y0 + SH * (0.18 + 0.3 * (Hash(c, 11) + 0.5));
                    if (Math.Abs(x - CX) < 420) x += x < CX ? -420 : 420;   // keep clear of the lonely box
                    b = TakeReal(M_DRIFT, x, y, at, scene, p >= 81 ? STAR : (c / 4) % 3 == 0 ? TREE : FLOWER,
                                 null, bar == BAR_QUIET && c % 16 == 0 ? "Windows は予期しないシャットダウンから回復しました。" : null);
                    b.gy = 1; b.vx = evD[q] * COL; b.wantFocus = true;
                }
                break;
            case S_LIGHT: // FINAL CHORUS — light the cell for this beat at the note's pitch, and fire sparks out of it
                if (grid != null)
                {
                    int cx = (c % 16) / 4;
                    int ry = Math.Max(0, Math.Min(gridR - 1, (int)((90 - p) * gridR / 27.0)));
                    Box g = grid[cx * gridR + ry];
                    g.lit = at;
                    if (r == 'L' && (rc / 16) % 4 != 3) g.wantFocus = true;
                    if ((r == 'L' || (r == 'B' && c % 4 == 0)) && c < LASTCOL - 8)
                    {
                        Box sp = Take(M_SPARK, g.tx, g.ty, at, scene, R01() < 0.5 ? STAR : FLOWER);
                        double ang = R01() * 2 * Math.PI;
                        sp.vx = Math.Cos(ang) * (500 + R01() * 500); sp.vy = -500 - R01() * 600; sp.lit = -1;
                    }
                    else if (r != 'L' && c < LASTCOL - 8)
                    {   // confetti: the harmony pops up everywhere, strobing and flashing, for a bar
                        int[] cf = { STAR, FLOWER, SUNF, BUTTERFLY, STAR, CHECK2 };
                        Box cb = Take(M_CONF, X0 + 190 + R01() * (SW - 380), Y0 + 100 + R01() * (SH - 200), at, scene, cf[rnd.Next(cf.Length)]);
                        cb.gx = rnd.Next(2);
                    }
                }
                break;
        }
    }

    static void BloomPlace(Box b, int k)
    {
        int petal = k % 5;
        double u = ((k / 5) % 8 + 0.5) / 8;
        double R0 = Math.Min(SW, SH) * 0.42;
        double ang = petal * 2 * Math.PI / 5 - Math.PI / 2 + (u - 0.5) * (2 * Math.PI / 5) * 0.8;
        double rr = R0 * (0.35 + 0.65 * Math.Pow(Math.Sin(Math.PI * u), 0.7));
        if (Math.Abs(u - 0.5) < 0.1) rr *= 0.85;   // the notch at the tip of a sakura petal
        b.a = ang; b.b = rr;
    }

    static void BloomPos(Box b, double tv, double grow)
    {
        double ang = b.a + BloomRot(tv / COL - b.gx * 0.8), R = b.b * grow;
        b.x = CX + R * Math.Cos(ang) * 1.5; b.y = CY + R * Math.Sin(ang);   // wide flower: use the screen's width
    }

    // bloom rotation: one notch per beat (a jump, no glide), reversing at the half-chorus crash.
    // The five petals take their notch one after another, 0.8 of a 16th apart: a ripple runs round
    // the flower on every beat (and the window manager only has to move a few boxes at a time).
    static double BloomRot(double cc)
    {
        double bt = Math.Floor(cc / 4), half = bloomRevBeat;
        return bt < half ? 0.21 * bt : 0.21 * (2 * half - bt);
    }

    // the build-up's ratchet (columns from the start of the pre-chorus): one step per beat, then per 8th
    // through its last two bars
    static double Depth(double cc)
    {
        double rc = cc - convCol0;
        if (rc < 96) return Math.Floor(rc / 4);
        if (rc < 112) return 24 + Math.Floor((rc - 96) / 2) * 0.5;
        return 28 + Math.Floor((Math.Min(rc, 127) - 112) / 2) * 0.5;
    }

    static void ConvPlace(Box b, double cc)
    {
        if (b.z % 2 == 1) cc -= 2;   // half the ring ticks on the beat, the other half on the "and"
        double d = Depth(Math.Max(cc, b.c)) - Depth(b.c);
        double R = 0.95 * Math.Exp(-0.16 * d), ang = b.a + 0.14 * d;
        b.x = CX + Math.Cos(ang) * R * (SW / 2.0 - 150); b.y = CY + Math.Sin(ang) * R * (SH / 2.0 - 80);
        b.b = R;
    }

    static void Finale()
    {
        finaleAt = T;
        CollapseAll(1.4, -1, true);
        foreach (Box b in boxes)
            if (b.inUse && b.shown) { b.ico = CHECK; SetText(b, "Task failed successfully."); }
        crashIconUntil = -9;
    }

    // a box grows wider in 8th-note steps while its note is held (dur seconds)
    static int Grow(Box b, double age, double dur) { return b.W + (int)Math.Min(180, 36 * Math.Floor(Math.Min(age, dur) / (2 * COL))); }

    // ------------------------------------------------------------------ per-frame motion
    static Box[] candB = new Box[512];
    static int[] candX = new int[512], candY = new int[512];

    static void Update(double dt, int frame)
    {
        int beatN = (int)Math.Floor(CV / 4);
        double beatT0 = beatN * 4 * COL;
        int ct = CurType;
        bool glitch = TV < glitchUntil && ct == S_GLITCH;
        int bar = (int)Math.Floor(CV / 16);
        double inBar = CV - bar * 16;
        // stutters: the two screen halves answer each other (last beat of a few bars; the bridge's beat repeat
        // speeds up from 16ths to 32nds; the bridge's Error stutters)
        int stutter = -1;
        if (finaleAt < 0)
        {
            if (Array.IndexOf(STUTTERBARS, bar) >= 0 && inBar >= 12) stutter = (int)(inBar - 12);
            else if (bar == BAR_BRIDGE + 7 && inBar >= 8) stutter = inBar < 12 ? (int)(inBar - 8) : 4 + (int)((inBar - 12) * 2);
            else if (bar == BAR_BRIDGE + 11 && inBar >= 8) stutter = (int)(inBar - 8);
        }
        bool crush = finaleAt < 0 && bar == BAR_BRIDGE + 3 && inBar >= 12;      // sample-rate crush: the glitch boxes shrink to scraps
        bool stop = finaleAt < 0 && StopTime(bar, inBar);
        double stopT0 = (bar * 16 + 12) * COL;
        bool tape = finaleAt < 0 && bar == BAR_QUIET - 1 && inBar >= 6;          // tape stop: everything sags and dies
        bool crashIco = TV < crashIconUntil;
        // title bars flash (active/inactive caption) on crashes, on the backbeat in the choruses,
        // and on every beat once the intensity is at the top
        bool chorus = ct == S_BLOOM || ct == S_VORTEX || ct == S_LIGHT || ct == S_CHAOS || (ct == S_GLITCH && bar >= BAR_BRIDGE);
        bool flash = finaleAt < 0 && !stop && (TV < crashIconUntil - 2 * COL || (chorus && INT >= 0.8 && SnareOn(0.1)));
        // at the top of the arc the kicks flash the title bars too, in a checkerboard that alternates every beat
        bool kflash = finaleAt < 0 && !stop && INT >= 0.97 && KickOn(0.08);
        bool jolt = TV - joltT >= 0 && TV - joltT < 0.1 && finaleAt < 0;
        while (stabs.Count > 0 && stabs.Peek() <= TV) { stabT = stabs.Dequeue(); stabN++; }
        int nc = 0;

        // end of the cascade: every snare of its last two bars empties a chunk of the Recycle Bins (they roll up and close)
        if (ct == S_CASC && bar >= SceneEndBar(curScene) - 2 && snareN != cascSnare)
        {
            cascSnare = snareN;
            int n = Math.Max(2, cascList.Count / (bar == SceneEndBar(curScene) - 2 ? 4 : 3));
            for (int k = 0; k < n && cascList.Count > 0; k++)
            {
                if (Alive(cascList[0], cascZ[0])) { cascList[0].ico = BINF; Roll(cascList[0], 0.1); }
                cascList.RemoveAt(0); cascZ.RemoveAt(0);
            }
        }
        // the end of the first riff: the really-opened staircase is sucked into the taskbar (minimize animation)
        if (ct == S_HOOK && !hookMin && bar == BAR_RIFF + 3 && inBar >= 12 && hookA != null)
        {
            hookMin = true;
            for (int i = 0; i < hookA.list.Count; i++)
                if (Alive(hookA.list[i], hookA.zs[i])) { Box b = hookA.list[i]; b.Show(7 /*SW_SHOWMINNOACTIVE*/); b.dispose = true; Retire(b, 0.6); }
            hookA.list.Clear(); hookA.zs.Clear();
            hookA.x = X0 + 230 - hookA.dx; hookA.y = Y0 + 120 - hookA.dy; hookA.dx = Math.Abs(hookA.dx); hookA.dy = Math.Abs(hookA.dy);
        }
        // outro fill (bar 143, last beat): the staircases are sucked into the taskbar, and come back on the downbeat
        if (ct == S_CHAOS && !chaosMin && bar == BAR_OUTRO + 7 && inBar >= 12 - 2)
        {
            chaosMin = true;
            foreach (RunSt r in chaosRuns)
                for (int i = 0; i < r.list.Count; i++) if (Alive(r.list[i], r.zs[i])) { r.list[i].Show(7 /*SW_SHOWMINNOACTIVE*/); r.list[i].prot = true; }
        }
        if (ct == S_CHAOS && chaosMin && !chaosRestore && bar >= BAR_OUTRO + 8)
        {
            chaosRestore = true;
            foreach (RunSt r in chaosRuns)
                for (int i = 0; i < r.list.Count; i++) if (Alive(r.list[i], r.zs[i])) { r.list[i].Show(4 /*SW_SHOWNOACTIVATE: restore*/); r.list[i].prot = false; }
        }
        if (fillRun != null && CV >= (fillBar + 1) * 16) { EndRun(fillRun, 0.12); fillRun = null; }
        // equalizer: on every beat the loudest column's peak box takes the focus
        if (ct == S_EQ && beatN != eqFocusBeat && grid != null && grid.Length == 10)
        {
            eqFocusBeat = beatN;
            int best = 0; float bv = -1;
            for (int k = 0; k < 5; k++) { float e = EnvAt(EQV[k]); if (e > bv) { bv = e; best = k; } }
            if (grid[5 + best] != null && grid[5 + best].inUse) grid[5 + best].Activate();
        }
        // glitch: the focus jumps to a random box on every snare
        if (ct == S_GLITCH && snareN != glitchFocusN && glitchList.Count > 0)
        {
            glitchFocusN = snareN;
            int k = rnd.Next(glitchList.Count);
            if (Alive(glitchList[k], glitchZ[k]) && glitchList[k].shown) glitchList[k].Activate();
        }

        if ((ct == S_TRAIL || ct == S_CHAOS) && finaleAt < 0 && Alive(hero1, hero1Z) && Alive(hero2, hero2Z) && T >= hero1.t0) HeroStep(dt, frame);

        for (int i = boxes.Count - 1; i >= 0; i--)
        {
            Box b = boxes[i];
            if (b.dead) { boxes.RemoveAt(i); freeList.Remove(b); continue; }
            if (b.closing || b.hwnd == IntPtr.Zero) continue;
            if (b.frozen)
            {   // a frozen box can't take requests: leave it alone (but get Windows to show its ghost)
                if (b.mode == M_LONELY && b.a == 1 && TV - b.sx > 5.7) { b.a = 2; b.PokeGhost(); }
                else if (b.mode == M_LONELY && b.a == 2 && TV - b.sx > 7.5) { b.a = 3; b.PokeGhost(); }
                continue;
            }
            if (!b.inUse)
            {   // park released boxes off-screen when there is spare move budget
                int px0 = (int)(PARKX - b.CW / 2), py0 = (int)(PARKY - b.CH / 2);
                if (b.mode == M_IDLE && (b.pubX != px0 || b.pubY != py0) && nc < candB.Length)
                {
                    b.x = PARKX; b.y = PARKY;
                    candB[nc] = b; candX[nc] = -99999; candY[nc] = 0; nc++;
                }
                continue;
            }
            if (b.real) b.shown = true;   // a real box is on screen from the moment it exists (its open animation)
            if (!b.shown && TV >= b.t0) b.shown = true;
            double age = Math.Max(0, TV - b.t0);
            double alpha = 255, bx = 0, by = 0;
            int ico = b.ico, sw = 0, sh = 0;
            bool urgent = !b.shown, hold = false, noAlpha = false;
            switch (b.mode)
            {
                case M_POP: // intro: a really-opened window; squashes and presses its button on every stab
                    {
                        double ss = TV - stabT;
                        bool hit = ss >= 0 && ss < 0.09 && TV - b.t0 > 0.15;
                        if (hit) { sw = (int)(b.W * 1.16); sh = (int)(b.H * 0.84); by = 0.08 * b.H; }
                        if (hit != (b.c > 0)) { b.Press(hit); b.c = hit ? 1 : 0; }
                        ico = b.gx == 3 ? (stabN % 2 == 0 ? XE2 : WARN2) : (hit || (ss >= 0 && ss < 0.12 && TV - b.t0 > 0.15) ? NOENT : b.ico);
                    }
                    break;
                case M_RUN: // staircase step: still; it presses its button on the beat while it is the newest
                    break;
                case M_KARAOKE: // marquee title, text typed out one character per 16th, button pressed on every beat
                    {
                        if (TV < SceneTime(b.scene)) { alpha = 0; break; }
                        int col = (int)Math.Floor(CV);
                        if (col != (int)b.lit)
                        {
                            b.lit = col;
                            int rel = col - SCB[b.scene] * 16;
                            string ph = KARAOKE[(rel / 32) % KARAOKE.Length];
                            int nch = Math.Min(ph.Length, rel % 32 + 1);
                            if (rel % 32 < ph.Length + 1) SetText(b, ph.Substring(0, nch));
                            int mo = rel % MARQUEE.Length;
                            b.SetCaption((MARQUEE.Substring(mo) + MARQUEE.Substring(0, mo)).Substring(0, 26));
                            bool down = rel % 4 == 0;
                            b.Press(down);
                            if (rel % 4 == 0) { string sfx = rel % 8 == 0 ? "ドン" : "カッ"; b.SetButtons("1", sfx, "6", sfx, "4", sfx); }
                        }
                        by = Thump(10);
                    }
                    break;
                case M_ZOOM: // the key change: maximize (DWM zooms it) to land on the downbeat, restore, then into the taskbar
                    {
                        double t128 = SceneTime(b.scene);
                        if (b.a == 0 && TV >= b.t0) { b.a = 1; b.Show(3 /*SW_SHOWMAXIMIZED*/); }
                        else if (b.a == 1 && TV >= t128 + 4 * COL) { b.a = 2; b.Show(4 /*restore*/); }
                        else if (b.a == 2 && TV >= t128 + 8 * COL) { b.a = 3; b.Show(7 /*minimize*/); }
                        else if (b.a == 3 && TV >= t128 + 12 * COL) { Release(b); continue; }
                        hold = true;
                    }
                    break;
                case M_LONELY: // breakdown: one box stops responding ("(Not Responding)"), and recovers for the drop
                    {
                        double tEnd = ((BAR_FINAL - 1) * 16 + 12) * COL;
                        if (b.a == 0 && age > 4 * COL) { b.a = 1; b.sx = TV; b.Freeze(tEnd); }
                        if (b.a >= 1 && TV >= tEnd + 2 * COL) { Release(b); continue; }
                        hold = true;
                    }
                    break;
                case M_DRIFT: // breakdown: sink one step per beat, sway on the 8ths, grow while the note is held; then really close
                    {
                        double a2 = Math.Max(0, Math.Floor(CV / 4) * 4 * COL - b.t0);
                        b.y = b.ty + 26 * Math.Floor(a2 / (4 * COL));
                        b.x = b.tx + ((int)Math.Floor(CV / 2) % 2 == 0 ? 6 : -6);
                        if (b.gy == 1) sw = Grow(b, age, b.vx);
                        if (age > 22 * COL) Roll(b, 0.12);
                    }
                    break;
                case M_STOMP: // fall so as to hit the ground exactly on the note, then a little bounce
                    if (TV < b.c)
                    {
                        double f = Math.Min(1, Math.Ceiling((b.c - TV) / 0.05) * 0.05 / 0.2);
                        b.y = b.ty - (b.ty - (Y0 - 160)) * f * f;
                        ico = WARN; urgent = true;
                    }
                    else
                    {
                        double a2 = TV - b.c;
                        b.y = b.ty - (a2 >= 0.07 && a2 < 0.14 ? 24 : 0);
                        if (a2 < 0.07) { sw = (int)(b.W * 1.2); sh = (int)(b.H * 0.75); }   // squash on landing
                        ico = a2 < 0.07 ? NOENT : ct == S_CHAOS ? SCRAMBLE[(beatN * 5 + b.gx * 3) % SCRAMBLE.Length] : (kickN + b.gx) % 2 == 0 ? XE : XE2;
                        if (ct != S_CHAOS || (b.gx + kickN) % 2 == 0) { by = Thump(26); bx = Shove(10); }
                        urgent = a2 < 0.15;
                    }
                    break;
                case M_FALL: // collapse / blast with gravity; the window follows the simulation at ~16 Hz
                    b.vy += 1900 * dt; b.sx += b.vx * dt; b.sy += b.vy * dt;
                    if (b.sy > Y0 + SH + b.H || b.sx < X0 - b.W || b.sx > X0 + SW + b.W || b.sy < Y0 - SH) { Release(b); continue; }
                    if (TV >= b.lit) { b.lit = TV + 0.07; b.x = b.sx; b.y = b.sy; }
                    urgent = true;
                    break;
                case M_CRUMBLE:
                    b.y = b.sy + (age > 0.08 ? 40 : 0) + (age > 0.16 ? 40 : 0);
                    break;
                case M_SPARK:
                    if (b.lit < 0) { b.lit = TV; b.sx = b.x; b.sy = b.y; }
                    b.vy += 1500 * dt; b.sx += b.vx * dt; b.sy += b.vy * dt;
                    if (b.sy > Y0 + SH + b.H || b.sx < X0 - b.W || b.sx > X0 + SW + b.W) { Release(b); continue; }
                    if (TV >= b.lit) { b.lit = TV + 0.066; b.x = b.sx; b.y = b.sy; }
                    if (age > 1.1) Retire(b, 0.15);
                    break;
                case M_PETAL: // falling petal, stepping down on the 8ths; snare gusts push the whole sky sideways
                    {
                        double tq = Math.Floor(CV / 2) * 2 * COL, a2 = Math.Max(0, tq - b.t0);
                        b.y = b.sy + b.vy * a2;
                        b.x = b.tx + b.a * Math.Sin(b.b * a2 + b.c);
                        if (b.y > Y0 + SH + b.H / 2) { Release(b); continue; }
                        alpha = 255 * Math.Min(1, (Y0 + SH + b.H * 0.5 - b.y) / 260);
                        if (snareN % 2 == 1) ico = b.ico == FLOWER ? STAR : FLOWER;
                        bx = Shove(34);
                    }
                    break;
                case M_CONV:
                    {
                        ConvPlace(b, CV);
                        if (b.b < 0.13) Retire(b, 0.08);
                        by = Thump(16);
                        if (b.gy == 1) sw = Grow(b, age, b.vx);
                        double rcv = CV - convCol0;
                        if (rcv >= 7 * 16) ico = snareN % 2 == 0 ? XE : NOENT;
                        else if (rcv >= 6 * 16 && SnareOn(0.1)) ico = XE2;
                    }
                    break;
                case M_BLOOM: // petal: grows in 3 steps, ratchets round on the beat
                    if (b.lit > 0 && TV >= b.lit) { Release(b); continue; }
                    BloomPos(b, TV, age < 0.05 ? 0.33 : age < 0.1 ? 0.66 : 1);
                    if (SnareOn(0.12)) ico = b.ico == STAR ? FLOWER : STAR;
                    break;
                case M_CENTER:
                    ico = KickOn(0.12) ? FLOWER : TREE;
                    if (KickOn(0.09)) { sw = (int)(b.W * 1.25); sh = (int)(b.H * 0.8); }   // squash and stretch on the kick
                    break;
                case M_SPIRAL: // spiral arm on a 16th grid: the two arms step on alternate 16ths; the discs spin a frame per beat
                    {
                        int par = b.gx % 2;
                        double k = Math.Floor((CV - par) / 2) * 2 + par;
                        double a2 = Math.Max(0, k * COL - b.t0);
                        double ang = b.a + a2 * 1.25 + 0.3 * Math.Floor(k / 4), R = 40 + 330 * a2;
                        b.x = CX + R * Math.Cos(ang); b.y = CY + R * Math.Sin(ang) * 0.72;
                        if (R > Math.Max(SW, SH) * 0.62) { Release(b); continue; }
                        ico = DISCS[(beatN + b.gx) % DISCS.Length];
                    }
                    break;
                case M_GLITCH: // glitch in (torn to random sizes), then torn sideways and in height by every snare
                    if (age < 0.25)
                    {
                        if (frame % 3 == 0) { b.a = R01() < 0.35 ? 70 : 255; b.gy = rnd.Next(SCRAMBLE.Length); b.b = 0.45 + R01() * 0.8; b.c = 0.35 + R01() * 0.8; }
                        alpha = b.a > 0 ? b.a : 255;
                        ico = SCRAMBLE[b.gy];
                        if (b.b > 0) { sw = (int)(b.W * b.b); sh = (int)(b.H * b.c); }
                        urgent = true;
                    }
                    else
                    {
                        int band = Math.Max(0, Math.Min(7, (int)((b.ty - Y0) * 8 / SH)));
                        bool sl = SnareOn(0.09);
                        b.x = b.tx + (sl ? sliceOff[band] * AMP : 0); b.y = b.ty;
                        if (sl && Math.Abs(sliceOff[band]) > 50) sh = (int)(b.H * 0.55);
                        if (SnareOn(0.06)) ico = SCRAMBLE[(snareN * 7 + (int)(b.z % 31)) % SCRAMBLE.Length];
                    }
                    if (crush)
                    {   // coarser every 16th
                        double h1 = Hash(b.z, (long)Math.Floor(CV)) + 0.5, h2 = Hash((long)Math.Floor(CV), b.z) + 0.5;
                        sw = (int)(b.W * (0.25 + 0.45 * h1)); sh = (int)(b.H * (0.25 + 0.35 * h2));
                    }
                    break;
                case M_LIGHT: // lightboard cell: ghosted, flares up and hops when its note plays
                    if (TV < SceneTime(b.scene)) { alpha = 0; break; }
                    {
                        double since = TV - b.lit;
                        bool lit = since >= 0 && since < 0.45;
                        bool head = b.gx == beatN % 4;
                        b.x = b.tx; b.y = b.ty - (since >= 0 && since < 0.1 ? 26 : 0);
                        alpha = !lit ? 55 : since < 0.12 ? 255 : since < 0.25 ? 190 : 120;
                        ico = lit && since < 0.3 ? STAR : SUNO;
                        if (head) { alpha = Math.Max(alpha, 150); if (!lit) ico = PLAY; }
                        if (bar >= SceneEndBar(b.scene) - 1) ico = SnareOn(0.06) ? NOENT : SUNF;   // the last bar strobes the board
                        if (lit || head) by = Thump(20);
                    }
                    break;
                case M_EQ: // equalizer bar: its height is the level (anchored at the bottom of the screen)
                case M_EQPEAK:
                    if (TV < SceneTime(b.scene)) { alpha = 0; break; }
                    {
                        int v = EQV[(int)b.c];
                        float e = EnvAt(v);
                        if (v == 5) e = Math.Max(e, EnvAt(4) * 0.8f);
                        e = Math.Min(1, e);
                        double span = SH - 120 - b.H - 140;
                        int hh = b.H + (int)(Math.Round(e * span / 40) * 40);
                        // every two bars the columns swap sides, in two steps on the downbeat
                        double cs = CV - eqCol0;
                        int k = (int)Math.Floor(cs / 32);
                        double ph = cs - k * 32;
                        double from = (k % 2 == 0) ? 4 - b.gx : b.gx, to = (k % 2 == 0) ? b.gx : 4 - b.gx;
                        if (k < 1) from = to = b.gx;
                        b.x = EqX(ph < 1 ? (from + to) / 2 : to);
                        double bottom = Y0 + SH - 16;
                        ico = (int)b.ph;
                        if (b.mode == M_EQ)
                        {
                            sh = hh; b.y = bottom - hh / 2.0;
                            if (e > 0.97) ico = VOLX;   // clipping!
                        }
                        else
                        {   // peak hold: jumps up with the level, falls back one step per 8th
                            int step = (int)Math.Floor(CV / 2);
                            if (step != (int)b.lit) { b.lit = step; b.b = Math.Max(0, b.b - 0.12); }
                            if (e > b.b) b.b = e;
                            int ph2 = b.H + (int)(Math.Round(b.b * span / 40) * 40);
                            b.y = bottom - ph2 - b.H / 2.0 - 8;
                            if (b.b > 0.97) ico = VOLX;
                        }
                    }
                    break;
                case M_CASC: // Recycle Bins: full for an instant on every snare (it is the Recycle sound)
                    ico = SnareOn(0.12) ? BINF : BINE;
                    break;
                case M_CONF: // final-chorus confetti: strobes on the 16ths for a beat, then holds; gone after a bar
                    if (age < 4 * COL) alpha = ((int)Math.Floor(CV) + b.gx) % 2 == 0 ? 255 : 96;
                    if (age > 15 * COL) Roll(b, 0.1);
                    by = Thump(14);
                    break;
                case M_HERO:
                    ico = heroIco;
                    by = Thump(18); bx = Shove(10);
                    if (KickOn(0.09)) { sw = (int)(b.W * 1.22); sh = (int)(b.H * 0.78); }   // squash and stretch on the kick
                    urgent = true;
                    if (frame % 2 == 1) hold = true;   // ~47 moves/s each is smooth enough
                    break;
                case M_TRAIL:
                    break;
            }
            if (b.rel > 0)
            {
                if (T >= b.rel) { Release(b); continue; }
                double fr = (b.rel - T) / b.fadeDur;
                // the system close animation is the fade: let it do it (most of the time)
                if (!b.roll && !b.real && fr < 1 && b.fadeDur >= 0.1 && b.shown && b.AlphaWanted >= 200 && (b.z % 5) != 0 && CanCloseNative(b, false))
                { HideClose(b); continue; }
                if (b.roll)
                {   // roll up to the title bar, top edge fixed
                    sh = fr > 0.5 ? b.H / 2 : 34;
                    if (sw == 0) sw = b.CW;
                    by += (sh - b.H) / 2.0;
                }
                else if (!b.real && !noAlpha) alpha *= Math.Max(0, Math.Min(1, fr));
            }
            if (tape && inBar >= 13 && !b.real && b.mode != M_LONELY) { Release(b); continue; }
            if (tape && b.shown && b.mode != M_LONELY)
            {   // the tape stop: every box sags towards the bottom in steps, then goes dark
                int k = Math.Min(6, (int)Math.Floor(inBar) - 5);
                sh = Math.Max(34, (int)(b.H * (1 - k / 7.0))); sw = b.W;
                by = (b.H - sh) / 2.0;
                ico = POWER;
                if (inBar >= 12) alpha = 0;
            }
            if (crashIco && b.shown && b.mode != M_EQ && b.mode != M_EQPEAK && b.mode != M_LIGHT) ico = (b.z % 2 == 0) ? XE2 : WARN2;
            if (stutter >= 0 && b.shown) alpha = ((b.x < CX) == (stutter % 2 == 0)) ? 255 : 0;
            if (stop && b.t0 < stopT0 && b.mode != M_ZOOM && b.mode != M_LONELY) alpha = 0;
            if (jolt && b.shown && b.mode != M_FALL) { bx += Hash(b.z, (long)(joltT * 100)) * 36 * AMP; by += Hash((long)(joltT * 100), b.z) * 36 * AMP; }
            if (glitch && frame % 2 == 0) { bx += (R01() - 0.5) * 140; by += (R01() - 0.5) * 70; }
            if (!b.shown) alpha = 0;
            // alpha in steps of 32 (fewer window operations); fully opaque stays exact
            int ia = alpha >= 250 ? 255 : (int)(Math.Round(alpha / 32) * 32);
            if (!noAlpha || ia < 255) b.SetAlpha(ia);
            // (in the outro, where everything else is going on too, only on crashes and for a quarter of the boxes per kick)
            bool fl = flash && (ct != S_CHAOS || TV < crashIconUntil - 2 * COL);
            bool kf = kflash && (b.z + beatN) % (ct == S_CHAOS ? 4 : 2) == 0;
            b.SetFlash(b.shown && (fl || kf || (b.mode == M_CONF && ((int)Math.Floor(CV / 2) + b.gx) % 2 == 0)));
            if (ico >= 0) b.SetIcon(IC[ico]);
            b.Resize(sw > 0 ? sw : b.W, sh > 0 ? sh : b.H);
            if (b.wantFocus && b.shown && ia > 0 && TV >= b.t0 && !noFocusDbg) { b.wantFocus = false; b.Activate(); }
            int px = (int)(b.x - b.CW / 2) + (int)bx, py = (int)(b.y - b.CH / 2) + (int)by;
            if ((px != b.pubX || py != b.pubY) && !hold)
            {
                if (urgent) Publish(b, (int)bx, (int)by);
                else if (nc < candB.Length) { candB[nc] = b; candX[nc] = (int)bx; candY[nc] = (int)by; nc++; }
            }
            if (b.shown && !b.revealLogged && b.revealedAt > b.t0 - 1)
            {
                b.revealLogged = true;
                if (debugLog) (b.real ? dbgLateReal : dbgLate).Add((b.revealedAt - b.t0) * 1000);
            }
            if (debugLog && alpha > 0) dbgVis++;
        }
        // non-urgent moves, within the budget; rotate who goes first so nothing starves
        int budget = MOVE_BUDGET;
        rot++;
        for (int k = 0; k < nc && budget > 0; k++)
        {
            int j = (k + rot) % nc;
            Box b = candB[j];
            if (candX[j] == -99999) { if (b.inUse) continue; Publish(b, 0, 0); }
            else Publish(b, candX[j], candY[j]);
            budget--;
            dbgMoves++;
        }
    }

    static void HeroStep(double dt, int frame)
    {
        // speed bursts on the kick, faster in the scene's last two bars; hero2 mirrors hero1
        bool roll = CV >= (SceneEndBar(curScene) - 2) * 16;
        bool chaos = CurType == S_CHAOS;
        double spd = (roll ? 1.5 : 1.0) * (KickOn(0.12) ? 2.2 : 1) * (chaos ? 1.25 : 1);
        double hw = hero1.W / 2.0, hh = hero1.H / 2.0;
        hero1.x += hero1.vx * spd * dt; hero1.y += hero1.vy * spd * dt;
        if (hero1.x < X0 + hw) { hero1.x = X0 + hw; hero1.vx = Math.Abs(hero1.vx); }
        if (hero1.x > CX + 260) { hero1.x = CX + 260; hero1.vx = -Math.Abs(hero1.vx); }
        if (hero1.y < Y0 + hh) { hero1.y = Y0 + hh; hero1.vy = Math.Abs(hero1.vy); }
        if (hero1.y > Y0 + SH - hh) { hero1.y = Y0 + SH - hh; hero1.vy = -Math.Abs(hero1.vy); }
        hero2.x = 2 * CX - hero1.x; hero2.y = hero1.y;
        double gap = chaos ? 130 : 64;   // trail spacing (wider in the outro, where everything else is going on too)
        if (Math.Pow(hero1.x - heroLX, 2) + Math.Pow(hero1.y - heroLY, 2) > gap * gap)
        {
            heroLX = hero1.x; heroLY = hero1.y;
            double life = (roll ? 0.6 : 1.0) * (0.55 + 0.45 * INT) * (chaos ? 0.7 : 1);
            foreach (Box h in new Box[] { hero1, hero2 })
            {
                Box cpy = Take(M_TRAIL, h.x, h.y, T + 0.025, curScene, heroIco);
                cpy.cap = h.cap; cpy.SetCaption(h.cap);
                if (!chaos) SetText(cpy, "An unknown error has occurred.");
                cpy.rel = T + life; cpy.fadeDur = 0.3; cpy.roll = chaos;
            }
            hero1.Raise(); hero2.Raise();
        }
    }

    // ------------------------------------------------------------------ diagnostics (/log)
    static int dbgMoves, dbgVis, dbgFrames, dbgWake0;
    static int[] dbgOp0 = new int[7];
    static long dbgUpd, dbgEv;
    static Stopwatch visSw = Stopwatch.StartNew();
    static double dbgT0 = -99, dbgMaxDt;
    static List<double> dbgLate = new List<double>(), dbgLateReal = new List<double>();
    static void DebugStats(double dt)
    {
        if (!debugLog) return;
        dbgFrames++; dbgMaxDt = Math.Max(dbgMaxDt, dt);
        if (T - dbgT0 < 1) return;
        if (dbgT0 > -90)
        {
            string late = "";
            if (dbgLate.Count > 0)
            {
                dbgLate.Sort();
                late = string.Format(System.Globalization.CultureInfo.InvariantCulture, " | reveals {0}: late ms min {1:F0} med {2:F0} p90 {3:F0} max {4:F0}",
                    dbgLate.Count, dbgLate[0], dbgLate[dbgLate.Count / 2], dbgLate[dbgLate.Count * 9 / 10], dbgLate[dbgLate.Count - 1]);
                dbgLate.Clear();
            }
            if (dbgLateReal.Count > 0)
            {
                dbgLateReal.Sort();
                late += string.Format(System.Globalization.CultureInfo.InvariantCulture, " | REAL boxes {0}: late ms min {1:F0} med {2:F0} max {3:F0} (createLat {4:F0} ms)",
                    dbgLateReal.Count, dbgLateReal[0], dbgLateReal[dbgLateReal.Count / 2], dbgLateReal[dbgLateReal.Count - 1], Box.CreateLat * 1000);
                dbgLateReal.Clear();
            }
            int wk = Box.WakeCount;
            late += string.Format(System.Globalization.CultureInfo.InvariantCulture, " | I={0:F2} cap={1} threads={2} wakes/s={3:F0} backlog={4}",
                INT, Cap(INT), ThreadCount(), (wk - dbgWake0) / (T - dbgT0), Box.WakeBacklog);
            dbgWake0 = wk;
            late += " closes native/recycled=" + nativeCloses + "/" + recycled + " (visible " + refusedVis + ")"; nativeCloses = recycled = refusedVis = 0;
            if (Box.LastPoke != "") { late += " POKE " + Box.LastPoke; Box.LastPoke = ""; }
            late += " ops/s r,cap,ico,txt,fl,mv,a=";
            for (int k = 0; k < 7; k++) { int v = Box.OpCount[k]; late += ((v - dbgOp0[k]) / (T - dbgT0)).ToString("F0") + (k < 6 ? "," : ""); dbgOp0[k] = v; }
            Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "LAT={12:F0}ms T={0:F1} bar={1:F1} fps={2:F0} maxdt={3:F0}ms budgetedMoves/s={4:F0} visible={5:F0} inuse={6} free={7} pool={8} upd={10:F0}ms/s ev={11:F0}ms/s{9}",
                T, CC / 16, dbgFrames / (T - dbgT0), dbgMaxDt * 1000, dbgMoves / (T - dbgT0), dbgVis / (double)Math.Max(1, dbgFrames),
                InUse(), freeList.Count, boxes.Count, late, dbgUpd * 1000.0 / Stopwatch.Frequency / (T - dbgT0), dbgEv * 1000.0 / Stopwatch.Frequency / (T - dbgT0), LAT * 1000) + BoxStats());
        }
        dbgT0 = T; dbgFrames = 0; dbgMoves = 0; dbgUpd = 0; dbgEv = 0; dbgVis = 0; dbgMaxDt = 0;
    }
    static string BoxStats() { return ""; }
    static int thrN, thrF;
    static int ThreadCount()
    {   // Process.Threads is slow: refresh every 10 s
        if (thrF++ % 10 == 0) try { thrN = Process.GetCurrentProcess().Threads.Count; } catch { }
        return thrN;
    }
    static int InUse() { int n = 0; foreach (Box b in boxes) if (b.inUse) n++; return n; }
}
