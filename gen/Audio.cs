using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;


// Audio: loads C:\Windows\Media sounds and renders song.mid with them (owned by the audio side).
//
//   melody   Windows Ding, looped seamlessly so it can hold the MIDI's note lengths, with vibrato on long notes
//            (+ Print complete in the choruses, + Battery Critical an octave down in the key-change chorus)
//   harmony  violin thirds: Battery Critical    piano chords: Critical Stop    koto / pizzicato: plucked Windows Default
//   bass     the MIDI's bass line on Critical Stop + Windows Default, side-chained    pad  Notify System Generic
//   kick     Windows Default with a fast pitch drop (909 style) + Critical Stop / Navigation Start click,
//            soft-clipped on its own bus; everything else ducks under it (side-chain pump)
//   snare    Windows Default body + Windows Recycle crumple + Menu Command snap (+ a Recycle clap in the choruses)
//   hats     Navigation Start (closed), Menu Command + Recycle (open)      toms   Windows Default, pitch-dropped
//   crash    Windows Error + Exclamation      risers  reversed Error / Exclamation, granular Recycle sweeps
//   ear candy  Windows Logon (power-on, and the reboot after the tape stop), Unlock (pre-choruses), Hardware Insert /
//            Remove (call and response), reversed chimes into the choruses, Startup blips, Error stutters,
//            sample-rate crush and beat repeat in the bridge, Shutdown + tape stop, tada at the end
//   space    reverb (Freeverb style) + dotted-8th ping-pong delay on the chorus melody
//   master   side-chain sum, per-section mix automation (sparse start, fast build), DC block, soft clipper + look-ahead limiter
static partial class App
{
    // =================================================================== AUDIO
    class Smp { public float[] d = new float[0], r = new float[0], sus; public int rate = SR, susAt; }
    static float[] mL, mR, bB, kB, rvB, dlB;   // main (stereo), side-chained bass, kick, reverb / delay sends (all mono)
    static double SRV, SDL;                        // send levels used by the next voices

    static Smp LoadSmp(string name)
    {
        Smp s = new Smp();
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", name);
            byte[] f = File.ReadAllBytes(path);
            int off = 12, ch = 2, bits = 16, dOff = -1, dLen = 0;
            while (off + 8 <= f.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(f, off, 4);
                int sz = BitConverter.ToInt32(f, off + 4);
                if (id == "fmt ") { ch = BitConverter.ToInt16(f, off + 10); s.rate = BitConverter.ToInt32(f, off + 12); bits = BitConverter.ToInt16(f, off + 22); }
                if (id == "data") { dOff = off + 8; dLen = Math.Min(sz, f.Length - dOff); break; }
                off += 8 + sz + (sz & 1);
            }
            if (dOff < 0 || bits != 16 || ch < 1) return s;
            int n = Math.Min(dLen / (ch * 2), (int)(s.rate * 2.0));
            float[] tmp = new float[n];
            float pk = 1;
            for (int i = 0; i < n; i++)
            {
                tmp[i] = BitConverter.ToInt16(f, dOff + i * ch * 2);
                pk = Math.Max(pk, Math.Abs(tmp[i]));
            }
            int st = 0, en = n - 1;
            while (st < n - 1 && Math.Abs(tmp[st]) < pk * 0.04f) st++;
            while (en > st && Math.Abs(tmp[en]) < pk * 0.01f) en--;
            st = Math.Max(0, st - 16);
            s.d = new float[n - st + 2];
            for (int i = st; i < n; i++) s.d[i - st] = tmp[i] / pk;
            s.r = new float[en - st + 3];
            for (int i = st; i <= en; i++) s.r[en - i] = tmp[i] / pk;
        }
        catch { s = new Smp(); }
        return s;
    }

    // Play a sample: pitch semi0 -> semi1 (exponential with time constant tau, or linear over dur when tau = 0),
    // optional exponential amplitude decay, start offset (seconds into the sample), reversed playback.
    // L == R writes a mono bus. Also feeds the reverb / delay sends at SRV / SDL.
    static void V(float[] L, float[] R, Smp s, double t, double semi0, double semi1, double tau, double dur,
                  double vol, double pan, bool rev, double decay, double off)
    {
        float[] d = rev ? s.r : s.d;
        if (d.Length < 8 || vol == 0) return;
        float gl = (float)(Math.Cos((pan + 1) * Math.PI / 4) * 1.414), gr = (float)(Math.Sin((pan + 1) * Math.PI / 4) * 1.414);
        int i0 = (int)Math.Round(t * SR), nS = Math.Max(1, (int)(dur * SR)), nR = (int)(0.03 * SR), n = nS + nR;
        int Lm = d.Length - 3, jEnd = Math.Min(n, L.Length - i0);
        double bs = (double)s.rate / SR, p = Math.Max(0, off * s.rate);
        bool glide = semi1 != semi0, mono = L == R;
        double ratio = Math.Pow(2, semi0 / 12.0) * bs;
        float dk = decay > 0 ? (float)Math.Exp(-1.0 / (decay * SR)) : 1f, amp = (float)vol, invR = 1f / nR;
        float[] rv = SRV != 0 ? rvB : null, dl = SDL != 0 ? dlB : null;
        float srv = (float)SRV, sdl = (float)SDL;
        for (int j = 0; j < jEnd; j++)
        {
            int ip = (int)p;
            if (ip > Lm) break;
            float a = d[ip], v = (a + (d[ip + 1] - a) * (float)(p - ip)) * amp;
            if (j >= nS) v *= (n - j) * invR;
            amp *= dk;
            if (glide && (j & 15) == 15)
            {
                double sm = tau > 0 ? semi1 + (semi0 - semi1) * Math.Exp(-j / (tau * SR))
                                    : semi0 + (semi1 - semi0) * Math.Min(1.0, j / (double)nS);
                ratio = Math.Pow(2, sm / 12.0) * bs;
            }
            p += ratio;
            int idx = i0 + j;
            if (idx < 0) continue;
            if (mono) L[idx] += v; else { L[idx] += v * gl; R[idx] += v * gr; }
            if (rv != null) rv[idx] += v * srv;
            if (dl != null) dl[idx] += v * sdl;
        }
    }
    // Make a sample sustainable: a loop of k periods of f0 starting ls seconds in, crossfaded so that it repeats seamlessly.
    // Playback reads d[] up to susAt, then cycles through sus[] for as long as the note lasts.
    static void MakeLoop(Smp s, double ls, double f0, int k)
    {
        int a = (int)(ls * s.rate), L = (int)Math.Round(k * s.rate / f0), X = Math.Min(L / 2, 700);
        if (s.d.Length < a + 2 * L + 4) return;
        s.sus = new float[L];
        for (int i = 0; i < L; i++)
        {
            float w = i < X ? i / (float)X : 1;
            s.sus[i] = s.d[a + i] * w + (i < X ? s.d[a + L + i] * (1 - w) : 0);
        }
        s.susAt = a + L;
    }

    // Sustained voice (the melody): held for dur, gentle decay, delayed vibrato (depth in semitones).
    static void VS(Smp s, double t, double semi, double dur, double vol, double pan, double vib)
    {
        if (s.sus == null) { V(mL, mR, s, t, semi, semi, 0, dur, vol, pan, false, 0, 0); return; }
        float[] d = s.d, u = s.sus;
        int Lp = u.Length, head = s.susAt;
        float gl = (float)(Math.Cos((pan + 1) * Math.PI / 4) * 1.414), gr = (float)(Math.Sin((pan + 1) * Math.PI / 4) * 1.414);
        int i0 = (int)Math.Round(t * SR), nS = Math.Max(1, (int)(dur * SR)), nR = (int)(0.045 * SR), n = nS + nR;
        int jEnd = Math.Min(n, mL.Length - i0), vStart = (int)(0.16 * SR), vRamp = (int)(0.3 * SR);
        double bs = (double)s.rate / SR, r0 = Math.Pow(2, semi / 12.0) * bs, ratio = r0, p = 0, w = 2 * Math.PI * 5.6 / SR;
        float amp = (float)vol, dk = (float)Math.Exp(-1.0 / (1.8 * SR)), invR = 1f / nR;
        float[] rv = SRV != 0 ? rvB : null, dl = SDL != 0 ? dlB : null;
        float srv = (float)SRV, sdl = (float)SDL;
        for (int j = 0; j < jEnd; j++)
        {
            float a, b, fr;
            if (p < head) { int ip = (int)p; a = d[ip]; b = d[ip + 1]; fr = (float)(p - ip); }
            else
            {
                double q = (p - head) % Lp; int ip = (int)q;
                a = u[ip]; b = u[ip + 1 == Lp ? 0 : ip + 1]; fr = (float)(q - ip);
            }
            float v = (a + (b - a) * fr) * amp;
            if (j >= nS) v *= (n - j) * invR;
            amp *= dk;
            if (vib > 0 && j > vStart && (j & 15) == 0)
                ratio = r0 * Math.Pow(2, vib * Math.Min(1.0, (j - vStart) / (double)vRamp) * Math.Sin(w * (j - vStart)) / 12.0);
            p += ratio;
            int idx = i0 + j;
            if (idx < 0) continue;
            mL[idx] += v * gl; mR[idx] += v * gr;
            if (rv != null) rv[idx] += v * srv;
            if (dl != null) dl[idx] += v * sdl;
        }
    }

    static void Add(float[] L, float[] R, Smp s, double t, double semi0, double semi1, double dur, double vol, double pan, bool rev)
    {
        V(L, R, s, t, semi0, semi1, 0, dur, vol, pan, rev, 0, 0);
    }
    static void Add(Smp s, double t, double semi, double dur, double vol, double pan)
    {
        V(mL, mR, s, t, semi, semi, 0, dur, vol, pan, false, 0, 0);
    }
    static void Send(double rv, double dl) { SRV = rv; SDL = dl; }

    static void Env(int v, double t, double peak, double decay)
    {
        float[] e = env[v];
        int f0 = (int)(t * ENVHZ), f1 = Math.Min(e.Length - 1, f0 + (int)(decay * 5 * ENVHZ));
        for (int f = Math.Max(0, f0); f <= f1; f++)
        {
            float val = (float)(peak * Math.Exp(-(f - f0) / (decay * ENVHZ)));
            if (val > e[f]) e[f] = val;
        }
    }

    // ------------------------------------------------------------------ song map
    // parts: 0 stomp, 1 riff, 2 riff2, 3 verse, 4 pre, 5 chorus, 6 interlude, 7 verse 2, 8 pre 2, 9 chorus 2,
    //        10 transition, 11 bridge, 12 bridge lead-in, 13 pre 3, 14 quiet chorus, 15 final chorus, 16 outro, 17 end
    static int Part(int bar)
    {
        if (bar < BAR_RIFF) return 0; if (bar < BAR_RIFF2) return 1; if (bar < BAR_VERSE) return 2;
        if (bar < BAR_PRE) return 3; if (bar < BAR_CHORUS) return 4; if (bar < BAR_INTER) return 5;
        if (bar < BAR_VERSE2) return 6; if (bar < BAR_PRE2) return 7; if (bar < BAR_CHORUS2) return 8;
        if (bar < BAR_TRANS) return 9; if (bar < BAR_BRIDGE) return 10; if (bar < BAR_BRIDGE + 12) return 11;
        if (bar < BAR_PRE3) return 12; if (bar < BAR_QUIET) return 13; if (bar < BAR_FINAL) return 14;
        if (bar < BAR_OUTRO) return 15; if (bar < BAR_END) return 16; return 17;
    }
    static int PartStart(int bar)
    {
        int[] st = { BAR_STOMP, BAR_RIFF, BAR_RIFF2, BAR_VERSE, BAR_PRE, BAR_CHORUS, BAR_INTER, BAR_VERSE2, BAR_PRE2,
                     BAR_CHORUS2, BAR_TRANS, BAR_BRIDGE, BAR_BRIDGE + 12, BAR_PRE3, BAR_QUIET, BAR_FINAL, BAR_OUTRO, BAR_END };
        return st[Part(bar)];
    }
    static int Sec(int bar)
    {   // 0 hook, 1 stomp, 2 rock, 3 light, 4 drive, 5 build-up
        switch (Part(bar))
        {
            case 0: case 17: return 1;
            case 3: case 7: case 14: return 3;
            case 4: case 8: case 10: case 12: case 13: return 5;
            case 5: case 9: case 15: return 4;
            default: return 2;
        }
    }
    static bool IsChorus(int bar) { int p = Part(bar); return p == 5 || p == 9 || p == 15; }
    static bool IsPre(int bar) { int p = Part(bar); return p == 4 || p == 8 || p == 13; }
    // a stop-time beat (drums out, the pickup notes alone) right before these bars
    static bool StopBefore(int bar) { return bar == BAR_CHORUS || bar == BAR_CHORUS2 || bar == BAR_FINAL; }

    static List<double> kickTimes = new List<double>();

    // mix automation per bar: a sparse, quiet start that builds fast; choruses hit hardest, the key change hardest of all
    static double SecGain(double barPos)
    {
        int bar = (int)barPos, i = bar - PartStart(bar);
        switch (Part(bar))
        {
            case 0: return bar < 2 ? 0.6 : 0.68;
            case 1: return i < 4 ? 0.72 : 0.8;
            case 2: return 0.88;
            case 3: return 0.82;
            case 4: case 8: case 13: return 0.8 + 0.022 * i;
            case 5: case 9: return 1.0;
            case 6: return 0.93;
            case 7: return 0.86;
            case 10: return 0.92 + 0.02 * i;
            case 11: return 0.92;
            case 12: return 0.95;
            case 14: return i < 4 ? 0.7 : 0.74 + 0.04 * (i - 4);
            default: return 1.07;
        }
    }
    static double Ct(double col) { return LEADIN + col * COL; }
    static double Vel(string p, int k) { char c = p[k]; return c >= '1' && c <= '9' ? (c - '0') / 9.0 : 0; }

    // Drum patterns per bar: digits are velocities. Kick, snare, closed hat, open hat.
    static void Pat(int bar, out string k, out string s, out string h, out string o)
    {
        const string none = "................", four = "9...9...9...9...";
        k = s = h = o = none;
        int part = Part(bar), i = bar - PartStart(bar);
        switch (part)
        {
            case 0:   // the piano stomp: only a kick under the 3-3-2 chords at first, then it fills in
                if (bar == 0) k = "9...............";
                else if (bar == 1) k = "9..9..9.9...9...";
                else if (bar == 2) { k = "9..9..9.9..9..9."; h = "4.2.4.2.4.2.4.2."; }
                else { k = four; h = "5.3.5.3.5.3.5.3."; }
                return;
            case 1:   // the riff, still light
                if (i < 4) { k = "9.......9......."; h = "5.3.5.3.5.3.5.3."; }
                else { k = "9.....8.9......."; s = "....8.......8..."; h = "6.3.6.3.6.3.6363"; }
                if (i == 7) s = "....8...........";   // tom fill
                return;
            case 2: case 6: case 16:   // full riff: rock beat with ghost notes; the outro rides four on the floor
                k = "9.....8.9.....8."; s = "....9..3....9..3"; h = "8.4.6.4.8.4.6.4."; o = "..............6.";
                if (part == 6) { h = "8.5.7.5.8.5.7.5."; o = "......5.......6."; }
                if (part == 16) { k = four; s = "....9.......9..."; h = "75.575.575.575.5"; o = "..8...8...8...8."; }
                if (i == 7 && part != 16) { k = "9..9..9.9......."; s = none; o = none; }   // the 3-3-2 hook, then a fill
                if (part == 16 && (bar == BAR_END - 1)) { k = "9..9..9.9......."; s = none; o = none; h = "75.575.5........"; }
                return;
            case 3: case 7:   // verses (the second one busier)
                k = "9.......8.7....."; s = "....8.......8..."; h = "5232423252324232";
                if (part == 7) { k = "9.....7.8.7....."; h = "6343534363435343"; o = "..............5."; }
                if (i == 7) s = "....8...........";
                return;
            case 4: case 8: case 13:   // pre-chorus: four on the floor, the snare gets denser, then a stop
                k = four;
                if (i < 4) { s = "....9.......9..."; h = "6.4.6.4.6.4.6.4."; o = i < 2 ? none : "......5.......5."; }
                else if (i < 6) { s = "7...9...7...9..."; h = "6464646464646464"; o = "..6...6...6...6."; }
                else if (i == 6) { s = "7.7.8.8.8.8.9.9."; h = "6464646464646464"; o = "..7...7...7...7."; }
                else { k = part == 13 ? "9...9..........." : "9...9...9......."; h = part == 13 ? "646464.........." : "6464646464646..."; }
                return;
            case 5: case 9: case 15:   // choruses: four on the floor, open hats on the off-beats, claps
                k = four; s = "....9.......9..."; h = "64.464.464.464.4"; o = "..8...8...8...8.";
                if (part == 15) { h = "75.575.575.575.5"; o = "..9...9...9...9."; }
                if (i % 8 == 7) { s = "....9..........."; o = "..8...8...8....."; }
                return;
            case 10:   // repeated-note build
                k = four; h = "6464646464646464"; o = "..6...6...6...6.";
                s = i == 0 ? "....9.......9..." : i == 1 ? "8...9...8...9..." : i == 2 ? "7.7.8.8.8.8.9.9." : none;
                return;
            case 11:   // bridge: half time, then four on the floor, then the peak
                if (i < 4) { k = "9.........9....."; s = "........9......."; h = "5.3.5.3.5.3.5.3."; }
                else if (i < 8) { k = four; s = "....9.......9..."; h = "6.4.6.4.6.4.6.4."; o = "..5...5...5...5."; }
                else { k = four; s = "....9.......9..."; h = "6464646464646464"; o = "..7...7...7...7."; }
                if (i == 11) { s = "....9..........."; h = "6464646464......"; }   // Windows Error stutters
                return;
            case 12:   // bridge lead-in
                k = four; h = "6464646464646464"; s = i < 2 ? "....9.......9..." : i == 2 ? "7.7.8.8.8.8.9.9." : none;
                if (i == 3) { k = "9..9..9.9......."; h = "64646464........"; }
                return;
            case 14:   // quiet chorus: almost nothing, then a fast rebuild
                if (i < 4) { k = i == 0 ? none : "5..............."; }
                else if (i < 6) { k = "7.......7......."; h = "4.2.4.2.4.2.4.2."; }
                else if (i == 6) { k = four; s = "....7.......7..."; h = "5353535353535353"; }
                else { k = "9...9...9......."; h = "646464646464...."; }
                return;
            default:  // the last bar
                k = "9..9..9.9......."; s = k;
                return;
        }
    }

    // snare rolls / fills appended for special bars (col, velocity)
    static void Rolls(int bar, List<double> rc, List<double> rv)
    {
        double c0 = bar * 16;
        int part = Part(bar), i = bar - PartStart(bar);
        if (bar == BAR_RIFF - 1 || bar == BAR_BRIDGE - 1 || bar == BAR_PRE3 - 1)
        {   // 8ths then 16ths (then 32nds), crescendo
            for (int k = 0; k < 16; k++)
                if (k >= 8 || (k & 1) == 0) { rc.Add(c0 + k); rv.Add(0.3 + 0.7 * k / 15.0); }
            if (bar != BAR_RIFF - 1) for (int k = 0; k < 8; k++) { rc.Add(c0 + 12.25 + k * 0.5); rv.Add(0.7 + 0.04 * k); }
        }
        else if (StopBefore(bar + 1))
        {   // 16ths then 32nds into the stop-time beat
            for (int k = 0; k < 8; k++) { rc.Add(c0 + k); rv.Add(0.3 + 0.35 * k / 8.0); }
            for (int k = 0; k < 8; k++) { rc.Add(c0 + 8 + k * 0.5); rv.Add(0.65 + 0.35 * k / 7.0); }
        }
        else if (bar == BAR_QUIET - 1)
        {   // into the tape stop
            for (int k = 0; k < 6; k++) { rc.Add(c0 + k); rv.Add(0.5 + 0.1 * k); }
        }
        else if ((part == 2 || part == 6) && i == 7 || (part == 16 && i % 8 == 7 && bar != BAR_END - 1) ||
                 ((part == 5 || part == 9 || part == 15) && i % 8 == 7 && !StopBefore(bar + 1)) || (part == 12 && i == 3))
        {   // phrase fill: four 16ths on the last beat
            for (int k = 12; k < 16; k++) { rc.Add(c0 + k); rv.Add(0.6 + 0.13 * (k - 12)); }
        }
    }

    static byte[] RenderSong(double fromSec)
    {
        Smp ding = LoadSmp("Windows Ding.wav"), fail = LoadSmp("Windows Hardware Fail.wav"),
            stop = LoadSmp("Windows Critical Stop.wav"), recycle = LoadSmp("Windows Recycle.wav"),
            nav = LoadSmp("Windows Navigation Start.wav"), err = LoadSmp("Windows Error.wav"), tada = LoadSmp("tada.wav"),
            dflt = LoadSmp("Windows Default.wav"), pad = LoadSmp("Windows Notify System Generic.wav"),
            print = LoadSmp("Windows Print complete.wav"), excl = LoadSmp("Windows Exclamation.wav"),
            menu = LoadSmp("Windows Menu Command.wav"), logon = LoadSmp("Windows Logon.wav"),
            unlock = LoadSmp("Windows Unlock.wav"), hwIn = LoadSmp("Windows Hardware Insert.wav"),
            hwOut = LoadSmp("Windows Hardware Remove.wav"), chimes = LoadSmp("chimes.wav"),
            shut = LoadSmp("Windows Shutdown.wav"), notify = LoadSmp("notify.wav"), startup = LoadSmp("Windows Startup.wav"),
            batt = LoadSmp("Windows Battery Critical.wav"), msg = LoadSmp("Windows Notify Messaging.wav");
        MakeLoop(ding, 0.06, 879.2, 44);   // Windows Ding, looped seamlessly so the melody can hold long notes
        int N = (int)((LEADIN + (NCOLS + 28) * COL + 0.6) * SR);
        mL = new float[N]; mR = new float[N]; bB = new float[N]; kB = new float[N]; rvB = new float[N]; dlB = new float[N];
        for (int v = 0; v < 6; v++) env[v] = new float[N / SR * ENVHZ + ENVHZ * 2];
        kickTimes.Clear();

        // ---- the notes of song.mid
        // melody (L): looped Ding, monophonic, held for the MIDI's own durations, with vibrato on long notes
        int nxL = NCOLS + 8, hp = 0;
        for (int i = NEV - 1; i >= 0; i--)
        {
            int c = evC[i], m = evP[i] + TRANS, bar = c / 16, part = Part(bar);
            double t = Ct(c);
            char role = evR[i];
            if (role == 'L' && evT[i] == 'p' && bar >= BAR_RIFF) role = m < 55 ? 'B' : 'H';   // piano tops are only the lead in the intro
            bool ch = IsChorus(bar);
            if (role == 'L')
            {
                int len = Math.Max(1, Math.Min(evD[i], nxL - c));
                double du = len * COL;
                double vib = len >= 4 ? 0.2 : 0;
                Send(part == 14 ? 0.3 : 0.15, ch || part == 14 ? 0.18 : 0.05);
                VS(ding, t, m - 81, du, part == 0 ? 0.5 : 0.62, 0, vib);
                if (m < 67)
                {   // low riff notes: Ding gets dull far below its pitch, so Critical Stop adds the bite
                    Send(0.1, 0);
                    V(mL, mR, stop, t, m - 57, m - 57, 0, du, 0.3 * Math.Min(1, (67 - m) / 6.0), 0, false, 0.25, 0);
                }
                if (ch || part == 16)
                {   // Print complete doubles the chorus melody; the key-change chorus adds Battery Critical an octave down
                    Send(0.12, 0);
                    V(mL, mR, print, t, m - 82, m - 82, 0, du, 0.14, (c % 2 == 0) ? 0.35 : -0.35, false, 0, 0);
                    if (part == 15) V(mL, mR, batt, t, m - 12 - 81, m - 12 - 81, 0, du, 0.16, 0, false, 0.6, 0);
                }
                Env(5, t, 1, Math.Min(0.4, 0.1 + du * 0.3));
                nxL = c;
                continue;
            }
            double dur = Math.Max(1, evD[i]) * COL;
            // stop-time beat before a chorus: only the melody's pickup notes (and the riser) are heard
            if (StopBefore(bar + 1) && c % 16 >= 12) continue;
            if (StopBefore(bar + 1)) dur = Math.Min(dur, (bar * 16 + 12 - c) * COL);
            if (role == 'B')
            {   // the MIDI's own bass line: Critical Stop + a Windows Default octave, side-chained
                double du = Math.Min(dur, 6 * COL), dk = evD[i] <= 2 ? 0.22 : 0.45;
                double bv = part == 0 ? 0.55 : part == 14 ? 0.4 : 0.75;
                Send(0, 0);
                V(bB, bB, stop, t, m - 57, m - 57, 0, du * 0.92, bv, 0, false, dk, 0);
                V(bB, bB, dflt, t, m + 12 - 57, m + 12 - 57, 0, du * 0.75, bv * 0.22, 0, false, 0.15, 0);
                Env(3, t, part == 14 ? 0.6 : 1, 0.12);
                continue;
            }
            // harmony
            switch (evT[i])
            {
                case 'v':   // violin thirds under the melody: Battery Critical, panned away from the centre
                    Send(0.2, 0);
                    V(mL, mR, batt, t, m - 81, m - 81, 0, dur, 0.17, (hp++ % 2 == 0) ? -0.45 : 0.45, false, 0.5, 0);
                    Env(4, t, 1, 0.18);
                    break;
                case 'p':   // piano chords: Critical Stop stabs (the intro stomp is all piano)
                    Send(0.12, 0);
                    V(mL, mR, stop, t, m - 57, m - 57, 0, Math.Min(dur, 4 * COL), part == 0 ? 0.2 : 0.11, -0.25, false, 0.3, 0);
                    Env(4, t, part == 0 ? 1 : 0.7, 0.15);
                    break;
                case 'c':   // cello: Notify Messaging, mellow and sustained
                    Send(0.25, 0);
                    V(mL, mR, msg, t, m - 60, m - 60, 0, dur, 0.22, 0.2, false, 0, 0);
                    Env(4, t, 0.6, 0.3);
                    break;
                default:    // koto and pizzicato chords: plucked Windows Default, spread by pitch
                    Send(0.15, 0.04);
                    V(mL, mR, dflt, t, m - 57, m - 57, 0, Math.Min(dur, 3 * COL), evT[i] == 'z' ? 0.15 : 0.15, Math.Max(-0.7, Math.Min(0.7, (m - 53) / 14.0)), false, 0.14, 0);
                    Env(4, t, 0.6, 0.1);
                    break;
            }
        }

        // ---- chord roots per half bar (lowest note sounding) for the pad
        int halves = NCOLS / 8 + 2;
        int[] root = new int[halves];
        int[] lowAt = new int[halves];
        for (int h = 0; h < halves; h++) lowAt[h] = 999;
        for (int i = 0; i < NEV; i++) { int h = evC[i] / 8; if (h < halves) lowAt[h] = Math.Min(lowAt[h], evP[i] + TRANS); }
        int prev = 50;
        for (int h = 0; h < halves; h++)
        {
            if (lowAt[h] < 999)
            {
                int r = lowAt[h];
                while (r > 49) r -= 12;
                while (r < 38) r += 12;
                prev = r;
            }
            root[h] = prev;
        }

        // ---- drums and pad
        List<double> rc = new List<double>(), rvl = new List<double>();
        for (int bar = 0; bar <= BAR_END; bar++)
        {
            string pk, ps, ph, po;
            Pat(bar, out pk, out ps, out ph, out po);
            int part = Part(bar), pi = bar - PartStart(bar);
            bool clap = IsChorus(bar) || part == 16 || (part == 11 && pi >= 8);
            for (int k = 0; k < 16; k++)
            {
                int cc = bar * 16 + k;
                if (cc > LASTCOL + 4) break;
                double t = Ct(cc), v;
                if ((v = Vel(pk, k)) > 0) Kick(t, v, dflt, stop, nav);
                if ((v = Vel(ps, k)) > 0) Snare(t, v, 0, clap, dflt, recycle, menu);
                if ((v = Vel(ph, k)) > 0)
                {
                    Send(0, 0);
                    bool off = (k & 1) == 1;
                    V(mL, mR, nav, t, off ? 9 : 5, off ? 9 : 5, 0, 0.045, 0.28 * v, 0.4, false, 0, 0);
                    Env(2, t, v, 0.05);
                }
                if ((v = Vel(po, k)) > 0)
                {
                    Send(0.08, 0);
                    V(mL, mR, menu, t, -4, -4, 0, 0.16, 0.25 * v, -0.3, false, 0.07, 0);
                    V(mL, mR, recycle, t, 12, 12, 0, 0.14, 0.16 * v, -0.2, false, 0.06, 0.06);
                    Env(2, t, v, 0.12);
                }
            }
            // snare rolls and fills
            rc.Clear(); rvl.Clear();
            Rolls(bar, rc, rvl);
            for (int i = 0; i < rc.Count; i++)
            {
                double prog = (rc[i] - bar * 16) / 16.0;
                Snare(Ct(rc[i]), rvl[i], -2 + 7 * prog, false, dflt, recycle, menu);
            }
            // tom fills at the ends of some phrases (Windows Default, pitch-dropped)
            if ((part == 1 && pi == 7) || (part == 7 && pi == 3) || (part == 11 && pi == 3) || (part == 16 && pi == 3) || (part == 16 && pi == 11))
            {
                int[] tp = { -2, -5, -9, -12 };
                for (int j = 0; j < 4; j++)
                {
                    double t = Ct(bar * 16 + 12 + j);
                    Send(0.2, 0);
                    V(mL, mR, dflt, t, tp[j] + 3, tp[j] - 1, 0.04, 0.22, 0.55, 0.5 - j * 0.33, false, 0.12, 0);
                    Env(1, t, 0.8, 0.1);
                }
            }
            // pad: power chord per half bar in the build-ups, choruses, the bridge peak, the quiet chorus and the outro
            if (IsPre(bar) || IsChorus(bar) || part == 10 || part == 12 || part == 14 || part == 16 || (part == 11 && pi >= 8))
                for (int h = 0; h < 2; h++)
                {
                    int r = root[bar * 2 + h] + 12;
                    double t = Ct(bar * 16 + h * 8);
                    double du = (StopBefore(bar + 1) && h == 1) ? 4 * COL : 8 * COL;
                    double pv = IsPre(bar) ? 0.13 + 0.015 * pi : part == 14 ? 0.2 : 0.2;
                    Send(0.3, 0);
                    V(mL, mR, pad, t, r - 0.1 - 55, r - 0.1 - 55, 0, du, pv, -0.7, false, 0, 0);
                    V(mL, mR, pad, t, r + 0.1 - 55, r + 0.1 - 55, 0, du, pv, 0.7, false, 0, 0);
                }
        }

        // ---- crashes, risers, ear candy
        foreach (int bar in CRASHBARS)
        {
            double t = Ct(bar * 16);
            double cv = bar == BAR_FINAL ? 1.4 : 1;
            Send(0.3, 0);
            V(mL, mR, err, t, -1, -1, 0, 1.3, 0.3 * cv, -0.5, false, 0, 0);
            V(mL, mR, excl, t, 1, 1, 0, 1.3, 0.22 * cv, 0.5, false, 0, 0);
            V(mL, mR, recycle, t, -5, -5, 0, 0.5, 0.18 * cv, 0, false, 0.25, 0.05);
            Env(2, t, 1, 0.3);
        }
        foreach (int bar in RISERBARS) Riser(Ct(bar * 16), err, excl);
        // drops into the choruses: reversed chimes swell + sub boom (the key change gets a Critical Stop chord too)
        foreach (int bar in new int[] { BAR_CHORUS, BAR_CHORUS2, BAR_FINAL })
        {
            double t = Ct(bar * 16);
            Send(0.3, 0);
            double len = chimes.r.Length / (double)chimes.rate;
            V(mL, mR, chimes, t - len, bar == BAR_FINAL ? 2 : 0, bar == BAR_FINAL ? 2 : 0, 0, len, 0.3, 0, true, 0, 0);
            Send(0, 0);
            V(kB, kB, dflt, t, -10, -27, 0.07, 0.9, 0.85, 0, false, 0.35, 0);
            Env(0, t, 1, 0.3);
            if (bar == BAR_FINAL)
            {   // E minor stab: E, G, B
                Send(0.35, 0.2);
                foreach (int sm in new int[] { -5, -2, 2, 7 }) V(mL, mR, stop, t, sm, sm, 0, 0.8, 0.16, sm * 0.05, false, 0.4, 0);
                V(kB, kB, dflt, t + 0.003, -12, -31, 0.12, 1.4, 0.6, 0, false, 0.6, 0);
            }
        }
        // granular Recycle noise risers over the two bars before each drop
        foreach (int target in new int[] { BAR_CHORUS, BAR_CHORUS2, BAR_FINAL, BAR_BRIDGE, BAR_PRE3 })
        {
            int b0 = target - 2, ng = StopBefore(target) ? 56 : 64;   // stops where a stop-time beat starts
            for (int gi = 0; gi < ng; gi++)
            {
                double fr = gi / (double)(ng - 1);
                Send(0.3, 0);
                V(mL, mR, recycle, Ct(b0 * 16 + gi * 0.5), -12 + 24 * fr, -12 + 24 * fr + 1, 0, COL * 0.7, 0.03 + 0.2 * fr * fr,
                  (gi % 2 == 0 ? -1 : 1) * 0.6 * fr, false, 0.05, 0.05 + 0.03 * (gi % 5));
            }
        }
        // power-on: the Windows logon chord (+2 semitones: D, A, G) under the lead-in
        Send(0.25, 0);
        V(mL, mR, logon, 0.0, 2, 2, 0, 1.5, 0.55, 0, false, 0.9, 0);
        // a Notify ping in the held note at the end of the first riff
        Send(0.35, 0.3);
        V(mL, mR, notify, Ct((BAR_RIFF2 - 1) * 16 + 10), 0, 0, 0, 1.0, 0.2, 0.4, false, 0, 0);
        // pre-choruses start on a B-flat chord, and Windows Unlock is a B-flat major chord
        foreach (int bar in new int[] { BAR_PRE, BAR_PRE2, BAR_PRE3 })
        {
            Send(0.3, 0.15);
            V(mL, mR, unlock, Ct(bar * 16), 0, 0, 0, 1.9, 0.26, 0, false, 0, 0);
        }
        // verses: Hardware Insert / Hardware Remove answer each other on the held notes at the ends of phrases
        foreach (int v0 in new int[] { BAR_VERSE, BAR_VERSE2 })
        {
            Send(0.3, 0.25);
            V(mL, mR, hwIn, Ct((v0 + 3) * 16 + 12), 0, 0, 0, 0.8, 0.3, -0.45, false, 0, 0);
            V(mL, mR, hwOut, Ct((v0 + 7) * 16 + 12), 0, 0, 0, 0.8, 0.3, 0.45, false, 0, 0);
        }
        // chimes sparkle in the key-change chorus (E minor: A, D, E all fit)
        Send(0.35, 0.2);
        V(mL, mR, chimes, Ct((BAR_FINAL + 4) * 16), 0, 0, 0, 1.2, 0.25, -0.3, false, 0, 0);
        // bridge: Startup blips, then Windows Error stutters over the held note at the end of the arpeggios
        foreach (int bar in new int[] { BAR_BRIDGE + 1, BAR_BRIDGE + 5 })
        {
            Send(0.2, 0.3);
            V(mL, mR, startup, Ct(bar * 16 + 14), -1, -1, 0, 0.3, 0.3, 0.5, false, 0, 0);
        }
        for (int k = 0; k < 8; k++)
        {
            double t = Ct((BAR_BRIDGE + 11) * 16 + 8 + k);
            Send(0.1, 0);
            V(mL, mR, err, t, -1 + (k % 2) * 12, -1 + (k % 2) * 12, 0, 0.5 * COL, 0.3, (k % 2 == 0) ? -0.6 : 0.6, false, 0, 0);
            Env(1, t, 0.6, 0.05);
        }
        Send(0, 0);
        double tt = Ct(LASTCOL + 6);
        V(mL, mR, tada, tt, 2, 2, 0, 1.9, 0.8, 0, false, 0, 0);                 // E minor: tada +2 = B / E
        V(mL, mR, err, tt, 1, 1, 0, 1.5, 0.3, -0.5, false, 0, 0);
        V(mL, mR, excl, tt, 3, 3, 0, 1.5, 0.25, 0.5, false, 0, 0);
        Send(0.4, 0.3);
        V(mL, mR, chimes, tt, 0, 0, 0, 1.2, 0.3, 0, false, 0, 0);
        Send(0, 0);

        // ---- space: reverb + ping-pong delay, both into the main bus
        Reverb(N);
        PingPong(N, (int)(3 * COL * SR), 0.38);
        rvB = dlB = null;

        // ---- side-chain sum: the bass ducks hard under every kick, the rest pumps gently
        kickTimes.Sort();
        int ki = 0, ramp = (int)(0.002 * SR);
        float e = 0, edk = (float)Math.Exp(-1.0 / (0.1 * SR)), sg = (float)SecGain(0);
        const float KD = 2.0f;
        float kn = (float)Math.Tanh(KD);
        for (int i = 0; i < N; i++)
        {
            while (ki < kickTimes.Count && kickTimes[ki] * SR < i - ramp) ki++;
            if (ki < kickTimes.Count && kickTimes[ki] * SR <= i + ramp)
                e = Math.Max(e * edk, Math.Min(1, 1 - (float)((kickTimes[ki] * SR - i) / ramp)));   // 2 ms ramp into the duck
            else e *= edk;
            if ((i & 63) == 0) sg += ((float)SecGain(Math.Max(0, i / (double)SR - LEADIN) / (16 * COL)) - sg) * 0.25f;
            float dB = (1 - 0.85f * e) * sg, dM = (1 - 0.2f * e) * sg;
            float kx = kB[i] * KD, kk;
            if (kx > 3) kk = 1; else if (kx < -3) kk = -1; else kk = kx * (27 + kx * kx) / (27 + 9 * kx * kx);   // fast tanh
            kk = kk / kn * 0.85f * sg;
            float b = bB[i] * dB;
            mL[i] = mL[i] * dM + b + kk;
            mR[i] = mR[i] * dM + b + kk;
        }
        float[] g = kB;   // reuse the kick bus for the limiter gain
        bB = kB = null;

        // ---- time effects on the full mix: crush and beat repeat in the bridge, tape stop + Shutdown before the quiet chorus
        Crush(Ct((BAR_BRIDGE + 3) * 16 + 12), Ct((BAR_BRIDGE + 4) * 16));
        BeatRepeat((BAR_BRIDGE + 7) * 16 + 8);
        double ts = Ct((BAR_QUIET - 1) * 16 + 6);
        TapeStop(ts, Ct((BAR_QUIET - 1) * 16 + 12));
        Send(0, 0);
        V(mL, mR, shut, ts, 1, 1, 0, 0.9, 0.45, 0, false, 0, 0);
        // power back on: Logon (+2: D, A, G) over the quiet chorus
        V(mL, mR, logon, Ct(BAR_QUIET * 16), 2, 2, 0, 1.6, 0.4, 0, false, 0.8, 0);

        // ---- master: DC block, gain to a fixed chorus loudness, soft clipper, look-ahead limiter
        double zl = 0, zr = 0, pl = 0, pr = 0;
        for (int i = 0; i < N; i++)
        {
            double xl = mL[i], xr = mR[i];
            zl = xl - pl + 0.9965 * zl; pl = xl; zr = xr - pr + 0.9965 * zr; pr = xr;
            mL[i] = (float)zl; mR[i] = (float)zr;
        }
        int a0 = (int)(Ct(BAR_CHORUS * 16) * SR), a1 = (int)(Ct(BAR_INTER * 16) * SR);
        double ss = 0;
        for (int i = a0; i < a1; i++) ss += mL[i] * mL[i] + mR[i] * mR[i];
        double rms = Math.Sqrt(ss / (2.0 * (a1 - a0))) + 1e-9;
        float gain = (float)(Math.Pow(10, -7.6 / 20) / rms);
        const float CEIL = 0.94f;
        for (int i = 0; i < N; i++)
        {
            mL[i] = Clip(mL[i] * gain) / gain; mR[i] = Clip(mR[i] * gain) / gain;   // soft clipper ahead of the limiter
            float x = Math.Max(Math.Abs(mL[i]), Math.Abs(mR[i])) * gain;
            g[i] = x > CEIL ? CEIL / x : 1;
        }
        for (int i = N - 2; i >= 0; i--) g[i] = Math.Min(g[i], g[i + 1] + 0.015f);   // ~1.5 ms look-ahead ramp
        float gc = 1, rel = (float)(1 - Math.Exp(-1.0 / (0.06 * SR)));
        for (int i = 0; i < N; i++)
        {
            gc = Math.Min(g[i], gc + (1 - gc) * rel);
            g[i] = gc * gain;
        }

        int s0 = Math.Min(N - 1, (int)(fromSec * SR));
        int n = N - s0;
        byte[] wav = new byte[44 + n * 4];
        int[] hdr = { 0x46464952, 36 + n * 4, 0x45564157, 0x20746d66, 16, 0x00020001, SR, SR * 4, 0x00100004, 0x61746164, n * 4 };
        for (int i = 0; i < hdr.Length; i++) BitConverter.GetBytes(hdr[i]).CopyTo(wav, i * 4);
        for (int i = s0, o = 44; i < N; i++, o += 4)
        {
            short l = Pcm(mL[i] * g[i]), r = Pcm(mR[i] * g[i]);
            wav[o] = (byte)l; wav[o + 1] = (byte)(l >> 8); wav[o + 2] = (byte)r; wav[o + 3] = (byte)(r >> 8);
        }
        mL = mR = null;
        return wav;
    }

    // soft knee clipper: linear up to 0.7, then smoothly approaches 1.15
    static float Clip(float x)
    {
        float a = Math.Abs(x);
        if (a <= 0.7f) return x;
        float y = 0.7f + 0.45f * (float)Math.Tanh((a - 0.7f) / 0.45f);
        return x < 0 ? -y : y;
    }
    static short Pcm(float x)
    {
        if (x > 0.97f) x = 0.97f + 0.03f * (float)Math.Tanh((x - 0.97f) / 0.03f);
        else if (x < -0.97f) x = -0.97f - 0.03f * (float)Math.Tanh((-x - 0.97f) / 0.03f);
        return (short)(x * 32767);
    }

    static void Kick(double t, double v, Smp dflt, Smp stop, Smp nav)
    {
        Send(0, 0);
        V(kB, kB, dflt, t, 9, -22, 0.025, 0.22, 1.0 * v, 0, false, 0.15, 0);    // body: 909-style pitch drop to B1
        V(kB, kB, stop, t, -24, -24, 0, 0.09, 0.4 * v, 0, false, 0.05, 0);      // knock: Critical Stop two octaves down
        V(kB, kB, nav, t, -7, -7, 0, 0.02, 0.35 * v, 0, false, 0, 0);           // beater click
        kickTimes.Add(t);
        Env(0, t, v, 0.12);
    }

    static void Snare(double t, double v, double semi, bool clap, Smp dflt, Smp recycle, Smp menu)
    {
        Send(0.3 * v, 0);
        V(mL, mR, dflt, t, semi - 1, semi - 5, 0.015, 0.1, 0.85 * v, 0.05, false, 0.055, 0);     // body
        V(mL, mR, recycle, t, semi, semi, 0, 0.17, 1.45 * v, -0.05, false, 0.075, 0.06);          // crumple
        V(mL, mR, menu, t, semi - 3, semi - 3, 0, 0.04, 0.42 * v, 0, false, 0, 0.015);             // snap
        if (clap)
        {
            Send(0.35, 0);
            for (int j = 0; j < 3; j++)
                V(mL, mR, recycle, t - 0.012 + j * 0.009, 3, 3, 0, 0.05 + j * 0.04, 0.22 * v, j == 1 ? 0.3 : -0.3, false, 0.04, 0.06 + j * 0.02);
        }
        Env(1, t, v, 0.12);
    }

    // reversed Windows Error + Exclamation, ending exactly at tEnd
    static void Riser(double tEnd, Smp err, Smp excl)
    {
        Send(0.2, 0);
        double ratio = Math.Pow(2, -13 / 12.0) * err.rate / SR;
        double len = err.r.Length / ratio / SR;
        V(mL, mR, err, tEnd - len, -13, -13, 0, len, 0.34, -0.3, true, 0, 0);
        double r2 = Math.Pow(2, -11 / 12.0) * excl.rate / SR;
        V(mL, mR, excl, tEnd - excl.r.Length / r2 / SR, -11, -11, 0, 3, 0.22, 0.3, true, 0, 0);
        Send(0, 0);
    }

    // Freeverb-style stereo reverb of the mono send (run at half rate), added to the main bus
    static void Reverb(int N)
    {
        int[] cl = { 558, 594, 638, 678, 711, 745 };
        int[] al = { 278, 220 };
        float[][] cbL = new float[6][], cbR = new float[6][];
        int[] ciL = new int[6], ciR = new int[6];
        float[] fsL = new float[6], fsR = new float[6];
        for (int j = 0; j < 6; j++) { cbL[j] = new float[cl[j]]; cbR[j] = new float[cl[j] + 11]; }
        float[][] apL = new float[2][], apR = new float[2][];
        int[] aiL = new int[2], aiR = new int[2];
        for (int j = 0; j < 2; j++) { apL[j] = new float[al[j]]; apR[j] = new float[al[j] + 11]; }
        const float FB = 0.82f, DAMP = 0.3f, WET = 0.9f;
        int pre = (int)(0.018 * SR);
        float hp = 0, hpIn = 0, pL = 0, pR = 0;
        int quiet = 0;
        for (int i = pre; i + 1 < N; i += 2)
        {
            float x0 = (rvB[i - pre] + rvB[i + 1 - pre]) * 0.5f;
            hp = 0.94f * (hp + x0 - hpIn); hpIn = x0;              // high-pass the send (~200 Hz) to keep the lows clean
            float x = hp * 0.02f;
            if (x0 == 0) { if (++quiet > 2 * SR) continue; } else quiet = 0;
            float oL = 0, oR = 0;
            for (int j = 0; j < 6; j++)
            {
                float[] bl = cbL[j], br = cbR[j];
                int il = ciL[j], ir = ciR[j];
                float yl = bl[il], yr = br[ir];
                fsL[j] = yl * (1 - DAMP) + fsL[j] * DAMP; fsR[j] = yr * (1 - DAMP) + fsR[j] * DAMP;
                bl[il] = x + fsL[j] * FB; br[ir] = x + fsR[j] * FB;
                oL += yl; oR += yr;
                if (++ciL[j] == bl.Length) ciL[j] = 0;
                if (++ciR[j] == br.Length) ciR[j] = 0;
            }
            for (int j = 0; j < 2; j++)
            {
                float[] a = apL[j]; int k = aiL[j]; float bo = a[k]; a[k] = oL + bo * 0.5f; oL = bo - oL; if (++k == a.Length) k = 0; aiL[j] = k;
                a = apR[j]; k = aiR[j]; bo = a[k]; a[k] = oR + bo * 0.5f; oR = bo - oR; if (++k == a.Length) k = 0; aiR[j] = k;
            }
            oL *= WET; oR *= WET;
            mL[i] += (oL + pL) * 0.5f; mR[i] += (oR + pR) * 0.5f;
            mL[i + 1] += oL; mR[i + 1] += oR;
            pL = oL; pR = oR;
        }
    }

    // dotted-8th ping-pong delay of the mono send (left, right, left...), darker on every repeat
    static void PingPong(int N, int D, double fb)
    {
        float[] qL = new float[D], qR = new float[D];
        float lp = 0, f = (float)fb;
        for (int i = 0, k = 0; i < N; i++, k = k + 1 == D ? 0 : k + 1)
        {
            float oL = qL[k], oR = qR[k];
            lp += 0.45f * (oR - lp);
            qL[k] = dlB[i] + lp * f;
            qR[k] = oL * f;
            mL[i] += oL * 0.55f; mR[i] += oR * 0.55f;
        }
    }

    // sample-and-hold bit crush that gets coarser
    static void Crush(double t0, double t1)
    {
        int a = (int)(t0 * SR), b = Math.Min(mL.Length, (int)(t1 * SR));
        float hl = 0, hr = 0;
        for (int i = a; i < b; i++)
        {
            int hold = 4 + (int)(14.0 * (i - a) / (b - a));
            if ((i - a) % hold == 0) { hl = mL[i]; hr = mR[i]; }
            mL[i] = (float)Math.Round(hl * 12) / 12; mR[i] = (float)Math.Round(hr * 12) / 12;
        }
    }

    // DJ beat repeat: 4 x a 16th, then 8 x a 32nd rising in pitch
    static void BeatRepeat(int col)
    {
        int len = (int)(COL * SR), a = (int)(Ct(col) * SR);
        float[] sL = new float[len * 2], sR = new float[len * 2];
        Array.Copy(mL, a, sL, 0, len * 2); Array.Copy(mR, a, sR, 0, len * 2);
        for (int r = 1; r < 4; r++)
        {
            int o = a + r * len;
            for (int j = 0; j < len; j++)
            {
                float f = Math.Min(1, Math.Min(j / 40f, (len - j) / 120f));
                mL[o + j] = sL[j] * f; mR[o + j] = sR[j] * f;
            }
            Env(0, Ct(col + r), 0.8, 0.08); Env(1, Ct(col + r), 0.6, 0.08);
        }
        int h = len / 2, a2 = a + 4 * len;
        for (int r = 0; r < 8; r++)
        {
            double rate = Math.Pow(2, r / 12.0);
            int o = a2 + r * h;
            for (int j = 0; j < h; j++)
            {
                double p = j * rate; int ip = (int)p;
                float f = Math.Min(1, Math.Min(j / 30f, (h - j) / 80f)) * (0.7f + 0.3f * r / 7f);
                mL[o + j] = (float)(sL[ip] + (sL[ip + 1] - sL[ip]) * (p - ip)) * f;
                mR[o + j] = (float)(sR[ip] + (sR[ip + 1] - sR[ip]) * (p - ip)) * f;
            }
            Env(0, Ct(col + 4 + r * 0.5), 0.7, 0.05); Env(2, Ct(col + 4 + r * 0.5), 1, 0.05);
        }
    }

    // tape stop: the whole mix slows down to a halt between t0 and t1
    static void TapeStop(double t0, double t1)
    {
        int a = (int)(t0 * SR), D = (int)((t1 - t0) * SR);
        float[] sL = new float[D + 2], sR = new float[D + 2];
        Array.Copy(mL, a, sL, 0, D + 2); Array.Copy(mR, a, sR, 0, D + 2);
        double p = 0;
        for (int j = 0; j < D; j++)
        {
            double fr = (double)j / D, rate = Math.Pow(1 - fr, 1.3);
            int ip = (int)p;
            float g = (float)Math.Min(1, (1 - fr) * 4);
            mL[a + j] = (float)(sL[ip] + (sL[ip + 1] - sL[ip]) * (p - ip)) * g;
            mR[a + j] = (float)(sR[ip] + (sR[ip + 1] - sR[ip]) * (p - ip)) * g;
            p += rate;
        }
    }

    static float EnvAt(int v)
    {
        float[] e = env[v];
        int f = (int)((T + LEADIN) * ENVHZ);
        return f >= 0 && f < e.Length ? e[f] : 0;
    }

}
