"""Build Senbonzakura.exe: turn song.mid into note events, embed them in the C# sources and compile
with the C# compiler that ships with Windows (.NET Framework 4).
Usage: py -I build.py [--out NAME.exe]

Event encoding (6 characters each, alphabet A below):
  2 chars  column (16th note from the start of the song, 151 BPM)
  1 char   MIDI pitch - 32
  1 char   role: L melody (top violin note; top piano note in the intro stomp, bars 0-3),
                 B bass (lowest note of the onset, below G3), H everything else
  1 char   duration in 16ths (1..63)
  1 char   source track: p piano, v violin, k koto, z pizzicato, c cello
"""
import collections, os, subprocess, sys
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, 'tools'))
from midi import read_midi, notes

out_exe = 'Senbonzakura.exe'
if '--out' in sys.argv: out_exe = sys.argv[sys.argv.index('--out') + 1]

A = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_-"
TRK = 'pvkzc'                 # track index -> letter
PRIO = {'v': 0, 'p': 1, 'k': 2, 'z': 3, 'c': 4}

div, tracks = read_midi(os.path.join(HERE, 'song.mid'))
ns, _, _, _ = notes(div, tracks)
q = div / 4.0
ev = {}                       # (col, pitch) -> [dur, track]
for s, e, p, v, ch, ti in ns:
    c = int(round(s / q)); d = max(1, min(63, int(round((e - s) / q))))
    t = TRK[ti]; k = (c, p)
    if k not in ev or PRIO[t] < PRIO[ev[k][1]]: ev[k] = [max(d, ev.get(k, [0])[0]), t]
    else: ev[k][0] = max(ev[k][0], d)

violin_sounding = set()
for (c, p), (d, t) in ev.items():
    if t == 'v': violin_sounding.update(range(c, c + d))
on = collections.defaultdict(list)
for (c, p), (d, t) in ev.items(): on[c].append((p, d, t))

enc = []
for c in sorted(on):
    notes_c = sorted(on[c])
    vio = [p for p, d, t in notes_c if t == 'v']
    if vio: lead = max(vio)
    elif c < 4 * 16 and any(t == 'p' for p, d, t in notes_c): lead = max(p for p, d, t in notes_c if t == 'p')   # intro stomp only
    else: lead = None
    low = notes_c[0][0]
    for p, d, t in notes_c:
        r = 'L' if p == lead else ('B' if p == low and p < 55 else 'H')
        assert 32 <= p < 96 and c < 4096
        enc.append(A[c // 64] + A[c % 64] + A[p - 32] + r + A[d] + t)
ncols = max(c + d for (c, p), (d, t) in ev.items())
lastcol = max(on)

gen = os.path.join(HERE, 'gen'); os.makedirs(gen, exist_ok=True)
srcs = []
for name in ('Core', 'Audio', 'Show', 'Loader'):
    src = open(os.path.join(HERE, name + '.cs.in'), encoding='utf-8').read()
    src = src.replace('%%EVENTS%%', ''.join(enc)).replace('%%NCOLS%%', str(ncols)).replace('%%LASTCOL%%', str(lastcol))
    p = os.path.join(gen, name + '.cs'); open(p, 'w', encoding='utf-8-sig').write(src); srcs.append(p)
csc = os.path.join(os.environ['WINDIR'], r'Microsoft.NET\Framework64\v4.0.30319\csc.exe')
r = subprocess.run([csc, '/nologo', '/nowarn:649', '/codepage:65001', '/target:winexe', '/optimize+', '/platform:anycpu',
                    '/win32manifest:' + os.path.join(HERE, 'app.manifest'), '/out:' + os.path.join(HERE, out_exe)] + srcs, cwd=HERE)
print('events', len(enc), 'onsets', len(on), 'ncols', ncols, 'lastcol', lastcol)
raise SystemExit(r.returncode)
