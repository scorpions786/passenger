#!/usr/bin/env python3
"""Holds tests/Passenger.Tests/Tfvc/MicrosoftExchanges.xml, what Microsoft's own TFVC client sends and is answered, to
that client: Team Explorer Everywhere (MIT, named in THIRD_PARTY_NOTICES.md), whose source a checkout named by --from
FOLDER holds. Only its source runs, never its packaged command line, whose licence is another.

- Compiles it into artifacts/tee/ with tools/tfvc-exchanges/, the program that puts it to work and what stands in for
  the few classes of Eclipse it names, and the part of it that is C, by which it reads and marks files.
- Runs MicrosoftClientTests with it against the tests' stand-in server; --keep keeps what it sends anew.
"""
import argparse
import importlib.util
import os
import shutil
import subprocess
import sys

# Piped on Windows, each is the ANSI code page otherwise, which has no character for many a word, path or name.
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")
_spec = importlib.util.spec_from_file_location("unlinked", os.path.join(os.path.dirname(os.path.abspath(__file__)), "unlinked.py"))
unlinked = importlib.util.module_from_spec(_spec)
sys.modules[_spec.name] = unlinked
_spec.loader.exec_module(unlinked)

TOOL = "tools/tfvc-exchanges.py"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "artifacts", "tee")

MODULES = ["util", "logging", "jni", "core.httpclient", "core.ws.runtime", "core.ws", "core"]
SOURCES = ["src", "generated-src", "rest_core", "resources"]
LIBRARIES = ["com.microsoft.tfs.logging/lib", "com.microsoft.tfs.core.httpclient/libs", "com.microsoft.tfs.core/libs"]
# TEE's libraries in C, by the class each stands behind; the others are for signing in and for desktops.
NATIVE = {"filesystem": "filesystem_NativeFileSystem", "misc": "platformmisc_NativePlatformMisc", "synchronization": "synchronization_NativeSynchronization"}
# By system, whose name the JDK's folder of its own header has too: the compiler's flags, what is linked, and a library's ending.
SYSTEMS = {
    "linux": (["-shared", "-DLINUX", "-D_GNU_SOURCE", "-DHAS_STAT_MTIM"], ["-lpthread", "-lrt"], ".so"),
    "darwin": (["-dynamiclib", "-DMACOS_X", "-DHAS_STAT_MTIMESPEC"], ["-framework", "SystemConfiguration", "-framework", "CoreServices"], ".dylib"),
}


def fail(what):
    sys.exit(f"{TOOL}: {what}")


def program(name):
    """A program of the JDK, JAVA_HOME's where it names one."""
    home = os.environ.get("JAVA_HOME")
    found = shutil.which(name, path=os.path.join(home, "bin") if home else None)
    return found or fail(f"no {name} {'in JAVA_HOME' if home else 'on the PATH'}: it needs a JDK")


def run(command, **options):
    """Runs a program without the arguments a machine adds to every Java one, which it would say; the tool ends with it."""
    environment = {name: value for name, value in os.environ.items() if name not in ("JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS")}
    done = subprocess.run(command, env=environment, text=True, encoding="utf-8", errors="replace", **options)
    if done.returncode != 0:
        fail(f"{os.path.basename(command[0])} failed ({done.returncode})\n{done.stderr or ''}")
    return done


def quoted(values):
    """Values as a file of Java arguments holds them, one a line."""
    return "".join('"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"\n' for value in values)


def compile_java(source):
    """TEE's classes and the program's in one go, with the headers of what is C; the arguments that start the program."""
    folders = [folder for module in MODULES for kind in SOURCES if os.path.isdir(folder := os.path.join(source, f"com.microsoft.tfs.{module}", kind))]
    sources = [path for folder in [*folders, os.path.join(ROOT, "tools", "tfvc-exchanges")] for path in unlinked.files(TOOL, folder) if path.endswith(".java")]
    jars = [path for folder in LIBRARIES for path in unlinked.files(TOOL, os.path.join(source, folder)) if path.endswith(".jar")]
    with open(os.path.join(OUT, "sources.args"), "w", encoding="utf-8", newline="\n") as out:
        out.write(quoted(sources))
    print(f"Compiling {len(sources)} files of Java", flush=True)
    classes = os.path.join(OUT, "classes")
    run([program("javac"), "-J-Xmx3g", "-nowarn", "-Xlint:none", "-proc:none", "-encoding", "UTF-8", "--release", "8", "-cp", os.pathsep.join(jars), "-d", classes, "-h", os.path.join(OUT, "headers"),
         "@" + os.path.join(OUT, "sources.args")], stderr=subprocess.PIPE)
    # The words TEE says are files beside its sources.
    return ["-cp", os.pathsep.join([classes, *jars, *folders]), "-Djava.library.path=" + os.path.join(OUT, "native")]


def compile_c(source):
    """TEE's libraries in C, each of its own file and the two they share."""
    flags, linked, suffix = SYSTEMS[sys.platform]
    compiler = shutil.which("cc") or fail("no cc on the PATH: part of TEE is C")
    said = run([program("java"), "-XshowSettings:properties", "-version"], stderr=subprocess.PIPE).stderr
    java = os.path.join(next(line.split("=", 1)[1].strip() for line in said.splitlines() if line.strip().startswith("java.home =")), "include")
    headers, native = os.path.join(OUT, "headers"), os.path.join(OUT, "native")
    code = os.path.join(source, "com.microsoft.tfs.jni", "native-src")
    os.makedirs(native)
    print(f"Compiling {len(NATIVE)} libraries of C", flush=True)
    for name, of in NATIVE.items():
        # TEE's build names a header for its library, javac for its class.
        shutil.copyfile(os.path.join(headers, f"com_microsoft_tfs_jni_internal_{of}.h"), os.path.join(headers, f"native_{name}.h"))
        included = [f"-I{folder}" for folder in (java, os.path.join(java, sys.platform), headers, os.path.join(code, "common"), os.path.join(code, "unix"))]
        sources = [os.path.join(code, *path) for path in (("common", "util.c"), ("common", "objects.c"), ("unix", f"{name}_jni.c"))]
        run([compiler, "-std=gnu99", "-O1", "-fPIC", "-w", *flags, *included, "-o", os.path.join(native, f"libnative_{name}{suffix}"), *sources, *linked], stderr=subprocess.PIPE)


def test(chosen, **variables):
    environment = {**os.environ, "PATH": os.path.dirname(program("java")) + os.pathsep + os.environ.get("PATH", ""), "PASSENGER_TEE": OUT, **variables}
    code = subprocess.run([sys.executable, "-I", os.path.join(ROOT, "tools", "test-run.py"), chosen, "1"], cwd=ROOT, env=environment).returncode
    if code != 0:
        sys.exit(code)


def main():
    asked = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    asked.add_argument("--from", dest="checkout", metavar="FOLDER", required=True, help="a checkout of Team Explorer Everywhere, only read, at the commit tools/tfvc-requests.py names")
    asked.add_argument("--keep", action="store_true", help="keep what the client sends and is answered in place of what is kept, then hold a second run to it")
    given = asked.parse_args()
    if sys.platform not in SYSTEMS:
        fail("TEE sends other requests from Windows than those kept: run it on Linux or macOS")
    source = os.path.join(os.path.abspath(given.checkout), "source")
    if not os.path.isdir(os.path.join(source, "com.microsoft.tfs.core")):
        fail(f"{given.checkout} is no checkout of Team Explorer Everywhere")
    shutil.rmtree(OUT, ignore_errors=True)
    os.makedirs(OUT)
    arguments = compile_java(source)
    compile_c(source)
    with open(os.path.join(OUT, "java.args"), "w", encoding="utf-8", newline="\n") as out:
        out.write(quoted(arguments))
    if given.keep:
        test("Microsofts_client_reads", PASSENGER_TEE_KEEP="1")
    test("MicrosoftClientTests")


if __name__ == "__main__":
    main()
