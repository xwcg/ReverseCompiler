"""heavy.turn(): waits until no other heavy run is going on; the lock is freed when this process ends"""
import os as _o, sys as _s; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.dirname(_o.path.abspath(__file__))), _o.environ.get("RC_CODE", "rc"))); from rcpath import in_project; _here = _o.path.dirname(_o.path.abspath(__file__))  # noqa: E401,E402,E702
import os, sys, time
if os.name == "nt":
    import msvcrt
else:
    import fcntl
_H = []
def turn(note=""):
    if _H: return
    os.makedirs(in_project("agents"), exist_ok=True); p = in_project("agents/heavy.lock"); f = open(p, "a+"); t0 = time.time(); said = False
    while True:
        try:
            f.seek(0)
            if os.name == "nt": msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
            else: fcntl.lockf(f.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            break
        except OSError:
            if not said: print("waiting for another heavy run to end ..", file=sys.stderr, flush=True); said = True
            time.sleep(3)
    _H.append(f)
    if said: print("my turn after %.0f s" % (time.time() - t0), file=sys.stderr, flush=True)
