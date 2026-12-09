#!/usr/bin/env python3
"""Clipboard Sync's copy of Monolith's clipboard D-Bus interface must agree with Monolith's own.

Compares each method's in/out signatures and each signal's, which is what the bridge relies on. Skips (exit 0) when
Monolith isn't checked out next to this repo.
"""
import sys
from pathlib import Path

from gi.repository import Gio

HERE = Path(__file__).resolve().parent
OURS = HERE.parent / "src/ClipboardSync.Linux/Clipboard/monolith-clipboard.xml"
THEIRS = HERE.parents[2] / "monolith/extension/clipboard/interface.xml"
INTERFACE = "dev.mohammad.Clipboard"


def shape(path):
    interface = Gio.DBusNodeInfo.new_for_xml(path.read_text()).lookup_interface(INTERFACE)
    sig = lambda args: "".join(a.signature for a in args or [])  # noqa: E731
    return {
        "methods": {m.name: (sig(m.in_args), sig(m.out_args)) for m in interface.methods},
        "signals": {s.name: sig(s.args) for s in interface.signals},
    }


if not THEIRS.exists():
    print(f"skip: {THEIRS} not found")
    sys.exit(0)
if not OURS.exists():
    print(f"FAIL: {OURS} missing")
    sys.exit(1)
if shape(OURS) != shape(THEIRS):
    print(f"FAIL: {OURS.name} differs from Monolith's interface.xml\n ours:   {shape(OURS)}\n theirs: {shape(THEIRS)}")
    sys.exit(1)
print("OK: interface matches Monolith's")
