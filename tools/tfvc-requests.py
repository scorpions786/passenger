#!/usr/bin/env python3
"""Writes tests/Passenger.Tests/Tfvc/TfvcRequests.json, what TFVC's SOAP services take and answer, which the tests hold
Passenger's requests and the stand-in server's answers to, from the service classes of Microsoft's Team Explorer
Everywhere (MIT, named in THIRD_PARTY_NOTICES.md), generated from the servers' own descriptions:

- each operation of Repository.asmx v1.0 to v5.0 and of the location service: its parameters in order, and its answer;
- each type those reach: its attributes and elements in order, the xsi:type it says, and what one left out is taken for;
- each enumeration's values, and whether several may stand together.

The sources are fetched once into artifacts/tee-source/<commit>/, or read from a checkout named by --from FOLDER.
"""
import argparse
import concurrent.futures
import importlib.util
import json
import os
import re
import sys

# Piped on Windows, each is the ANSI code page otherwise, which has no character for many a word, path or name.
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")
_spec = importlib.util.spec_from_file_location("fetched", os.path.join(os.path.dirname(os.path.abspath(__file__)), "fetched.py"))
fetched = importlib.util.module_from_spec(_spec)
sys.modules[_spec.name] = fetched
_spec.loader.exec_module(fetched)

COMMIT = "21e0e598f3a7cc7c4b559939fb01960aac92ffce"
SOURCES = "source/com.microsoft.tfs.core.ws/generated-src"
OUT = os.path.join(fetched.ROOT, "tests", "Passenger.Tests", "Tfvc", "TfvcRequests.json")

VERSION_CONTROL = "ms/tfs/versioncontrol/clientservices/_03"
LOCATION = "ms/ws"
# Each service's name here, the package its classes are in and the class its operations are listed by.
SERVICES = [
    ("Repository v1.0", VERSION_CONTROL, "_RepositorySoap"),
    ("Repository v3.0", VERSION_CONTROL, "_RepositoryExtensionsSoap"),
    ("Repository v4.0", VERSION_CONTROL, "_Repository4Soap"),
    ("Repository v5.0", VERSION_CONTROL, "_Repository5Soap"),
    ("Location v3.0", LOCATION, "_LocationWebServiceSoap"),
]
# What stands for a type wherever it is held, each saying which it is; no class names those derived from it.
DERIVED = {
    "BaseLocalVersionUpdate": ["LocalVersionUpdate", "ServerItemLocalVersionUpdate"],
    "Item": ["WorkspaceItem"],
    "Mapping": ["WorkingFolder"],
    "SecurityChange": ["InheritanceChange", "PermissionChange"],
    "VersionSpec": ["ChangesetVersionSpec", "DateVersionSpec", "LabelVersionSpec", "LatestVersionSpec", "WorkspaceVersionSpec"],
}

NAMESPACE = re.compile(r'PORT_QNAME = new QName\(\s*"([^"]+)"')
OPERATION = re.compile(r'createSOAPRequest\(\s*"(\w+)"')
FIELD = re.compile(r'^    protected ([\w\[\]]+) (\w+)(?: = ([^;]+))?;$', re.M)
ABSTRACT = re.compile(r'^public abstract class _(\w+)', re.M)
EXTENDS = re.compile(r'^public (?:final |abstract )?class _\w+\s+extends (\w+)', re.M)
FLAG = re.compile(r'public static final _\w+_Flag (\w+) = new')
VALUE = re.compile(r'public static final _(\w+) (\w+) = new _\1\("([^"]+)"\)')
SAID = re.compile(r'"http://www.w3.org/2001/XMLSchema-instance",\s*"type",\s*"(\w+)"')
WRITTEN = re.compile(
    r'XMLStreamWriterHelper\.write(?P<simple>Element|Attribute)\(\s*writer,\s*"(?P<name>\w+)",\s*this\.(?P<field>\w+)(?:,\s*true)?\)'
    r'|this\.(?P<held>\w+)\.writeAs(?P<as>Element|Attribute)\(\s*writer,\s*"(?P<heldname>\w+)"\)'
    r'|writer\.writeStartElement\("(?P<start>\w+)"\)'
    r'|(?:XMLStreamWriterHelper\.writeElement\(\s*writer,\s*"(?P<itemname>\w+)",\s*)?this\.(?P<each>\w+)\[iterator0\](?:\.writeAsElement\(\s*writer,\s*"(?P<itemof>\w+)"\))?')
READ = re.compile(r'localName\.equalsIgnoreCase\("(\w+)"\)(.*?)this\.(\w+)\s*(?:=|\.)', re.S)

PRIMITIVES = {"String": "string", "int": "int", "short": "short", "long": "long", "boolean": "boolean", "Calendar": "dateTime",
              "byte[]": "base64", "Object": "any", "float": "float", "byte": "unsignedByte"}


def fail(what):
    sys.exit(f"tools/tfvc-requests.py: {what}")


def said_default(java):
    """What a field is where nothing sets it: the text its Java expression quotes, else the last name or number in it."""
    quoted = re.findall(r'"([^"]*)"', java)
    return quoted[-1] if quoted else re.findall(r'-?\w+', java)[-1]


class Sources:
    def __init__(self, checkout):
        self.checkout = checkout
        self.known = {}

    def text(self, path):
        if path not in self.known:
            whole = f"{SOURCES}/{path}.java"
            if self.checkout:
                with open(os.path.join(self.checkout, *whole.split("/")), encoding="utf-8") as read:
                    self.known[path] = read.read()
            else:
                self.known[path] = fetched.text(f"https://raw.githubusercontent.com/microsoft/team-explorer-everywhere/{COMMIT}/{whole}",
                                                os.path.join(fetched.ROOT, "artifacts", "tee-source", COMMIT, *whole.split("/")))
        return self.known[path]

    def ahead(self, paths):
        """The files read before they are asked for, several at once, as there are some hundreds to fetch the first time."""
        with concurrent.futures.ThreadPoolExecutor(8) as readers:
            list(readers.map(self.text, paths))


class Table:
    def __init__(self, sources):
        self.sources = sources
        self.types = {}
        self.enums = {}

    def kind(self, package, java):
        """What a field holds, as the table says it: a primitive, a type's or an enumeration's name, each read into the
        table, or the kind of an array's items with [] for each depth."""
        if java in PRIMITIVES:
            return PRIMITIVES[java]
        if java.endswith("[]"):
            return self.kind(package, java[:-2]) + "[]"
        if not java.startswith("_"):
            fail(f"{package}: a field of {java}, which is no type it knows")
        name = java[1:]
        if name not in self.types and name not in self.enums:
            self.read(package, name)
        return name

    def read(self, package, name):
        source = self.sources.text(f"{package}/_{name}")
        extends = EXTENDS.search(source)
        if extends and extends[1] in ("FlagSet", "Enumeration"):
            flags = extends[1] == "FlagSet"
            values = FLAG.findall(source) if flags else [v[2] for v in VALUE.findall(source)]
            if not values:
                fail(f"{name}: no value read")
            self.enums[name] = {"flags": flags, "values": values}
            return
        shape = self.types[name] = {}
        if ABSTRACT.search(source):
            shape["abstract"] = True
        shape.update(self.members(package, source))
        said = SAID.search(source)
        if said:
            shape["says"] = said[1]
        if extends:
            base = extends[1][1:]
            shape["base"] = base
            self.kind(package, extends[1])
        for derived in DERIVED.get(name, []):
            self.kind(package, f"_{derived}")

    def fields(self, package, source):
        """A class's fields, and those of the class it extends: each one's type and what it is where nothing sets it."""
        extends = EXTENDS.search(source)
        held = self.fields(package, self.sources.text(f"{package}/{extends[1]}")) if extends else {}
        held.update({name: (java, default or None) for java, name, default in FIELD.findall(source)})
        return held

    def members(self, package, source):
        """A class's attributes and elements: in the order they are written where it writes itself, else as it reads them."""
        fields = self.fields(package, source)
        writer = re.search(r'void writeAsElement\((.*?)\n    \}\n', source, re.S)
        reader = re.search(r'void readFromElement\((.*?)\n    \}\n', source, re.S)
        attributes, elements, items = [], [], {}
        if writer:
            named = None
            for m in WRITTEN.finditer(writer[1]):
                if m["simple"]:
                    (elements if m["simple"] == "Element" else attributes).append((m["name"], m["field"]))
                elif m["held"]:
                    (elements if m["as"] == "Element" else attributes).append((m["heldname"], m["held"]))
                elif m["start"]:
                    named = m["start"]
                elif m["each"]:
                    elements.append((named, m["each"]))
                    items[m["each"]] = m["itemname"] or m["itemof"]
        elif reader:
            split = reader[1].find("// Elements")
            split = len(reader[1]) if split < 0 else split
            attributes = [(m[1], m[3]) for m in READ.finditer(reader[1][:split])]
            elements = [(m[1], m[3]) for m in READ.finditer(reader[1][split:])]
        found = {}
        for where, listed in (("attributes", attributes), ("elements", elements)):
            members = []
            for name, field in listed:
                java, default = fields[field]
                member = {"name": name, "kind": self.kind(package, java)}
                if items.get(field):
                    member["item"] = items[field]
                if default is not None:
                    member["default"] = said_default(default)
                members.append(member)
            if members:
                found[where] = members
        missed = set(fields) - {f for _, f in attributes + elements}
        if missed and (writer or reader):
            fail(f"fields neither written nor read: {sorted(missed)}")
        return found


def main():
    asked = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    asked.add_argument("--from", dest="checkout", metavar="FOLDER", help="a checkout of Team Explorer Everywhere at the commit above")
    asked.add_argument("--check", action="store_true", help="write nothing; fail where the table would change")
    given = asked.parse_args()
    sources = Sources(given.checkout)
    table = Table(sources)
    services = {}
    for named, package, port in SERVICES:
        service = sources.text(f"{package}/{port}12Service")
        operations = {}
        names = OPERATION.findall(service)
        sources.ahead([f"{package}/{port}_{name}{end}" for name in names for end in ("", "Response")])
        for name in names:
            takes = table.members(package, sources.text(f"{package}/{port}_{name}"))
            gives = table.members(package, sources.text(f"{package}/{port}_{name}Response"))
            if "attributes" in takes or "attributes" in gives:
                fail(f"{named} {name}: an operation with attributes")
            operations[name] = {"takes": takes.get("elements", []), "gives": gives.get("elements", [])}
        services[named] = {"namespace": NAMESPACE.search(service)[1], "operations": operations}

    # One line an operation, a type and an enumeration, so a change is read as one.
    lines = ["{", f'  "source": "https://github.com/microsoft/team-explorer-everywhere/tree/{COMMIT}/{SOURCES}",', '  "services": {']
    for at, (named, service) in enumerate(services.items()):
        lines += [f"    {json.dumps(named)}: {{", f'      "namespace": {json.dumps(service["namespace"])},', '      "operations": {']
        lines += rows(service["operations"], "        ")
        lines += ["      }", "    }" + ("," if at < len(services) - 1 else "")]
    lines += ["  },", '  "types": {', *rows(dict(sorted(table.types.items())), "    "), "  },"]
    lines += ['  "enumerations": {', *rows(dict(sorted(table.enums.items())), "    "), "  }", "}"]
    text = "\n".join(lines) + "\n"
    if given.check:
        with open(OUT, encoding="utf-8") as read:
            if read.read() != text:
                fail(f"{os.path.relpath(OUT, fetched.ROOT)} is not what the sources say")
        return
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8", newline="\n") as out:
        out.write(text)
    print(f"{sum(len(s['operations']) for s in services.values())} operations, {len(table.types)} types, {len(table.enums)} enumerations")


def rows(held, indent):
    listed = list(held.items())
    return [f"{indent}{json.dumps(name)}: {json.dumps(value)}" + ("," if at < len(listed) - 1 else "") for at, (name, value) in enumerate(listed)]


if __name__ == "__main__":
    main()
