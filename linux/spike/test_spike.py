"""Tests for phonedeck_spike.py that need no radio. Skipped where dbus or gi is missing (CI)."""

import subprocess
import sys
from pathlib import Path

import pytest

pytest.importorskip("dbus")
pytest.importorskip("gi")


def test_log_survives_a_closed_pipe():
    """Ctrl+C stops `tee` as well, and the cleanup that logs after that must still run."""
    code = ("import sys, phonedeck_spike as p; sys.stdin.readline(); "
            "p.log('one'); p.log('two'); print('cleanup ran', file=sys.stderr)")
    child = subprocess.Popen([sys.executable, "-W", "ignore", "-c", code], cwd=Path(__file__).parent,
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    child.stdout.close()
    child.stdin.write("\n")
    child.stdin.close()
    errors = child.stderr.read()
    assert child.wait(timeout=10) == 0
    assert errors.strip() == "cleanup ran"
