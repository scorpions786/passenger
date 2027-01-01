import ctypes, os, subprocess, sys, tempfile
libc = ctypes.CDLL(None, use_errno=True)
ONE, TWO = "caf\u00e9", "cafe\u0301"
def shown(d): return [n.encode().hex() for n in os.listdir(d) if not n.startswith(".")]
def call(f, *a):
    ctypes.set_errno(0); r = f(*a); return "ok" if r == 0 else "errno %d" % ctypes.get_errno()
def rename(a, b): return call(libc.rename, a.encode(), b.encode())
def excl(a, b): return call(libc.renamex_np, a.encode(), b.encode(), ctypes.c_uint(4))
def rounds(root, what):
    print("==", what, "case", os.pathconf(root, 11), "preserving", os.pathconf(root, 12))
    for kind in ("folder", "file"):
        for a, b, named in ((ONE, TWO, "nfc>nfd"), (TWO, ONE, "nfd>nfc"), ("abc", "ABC", "case"), ("x" + ONE, "X" + TWO, "both")):
            for how, act in (("rename", rename), ("excl", excl)):
                d = tempfile.mkdtemp(dir=root)
                p, q = os.path.join(d, a), os.path.join(d, b)
                if kind == "folder":
                    os.mkdir(p); open(os.path.join(p, "in"), "w").close()
                else: open(p, "w").close()
                before = shown(d); said = act(p, q)
                print(kind, named, how, said, "CHANGED" if shown(d) != before else "same", before, shown(d))
rounds(tempfile.mkdtemp(), "the runner's own disk")
for fs in ("APFS", "HFS+", "ExFAT", "MS-DOS FAT32"):
    t = tempfile.mkdtemp(); img, m = os.path.join(t, "i.dmg"), os.path.join(t, "m"); os.mkdir(m)
    subprocess.run(["hdiutil", "create", "-size", "64m", "-fs", fs, "-volname", "P", "-ov", img, "-quiet"], check=True)
    subprocess.run(["hdiutil", "attach", img, "-nobrowse", "-noautoopen", "-mountpoint", m, "-quiet"], check=True)
    try: rounds(m, fs)
    except Exception as e: print(fs, "failed", repr(e))
    subprocess.run(["hdiutil", "detach", m, "-force", "-quiet"])
