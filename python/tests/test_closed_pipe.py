"""A write into a pipe nobody reads: the same event has two names, one of them on Windows only."""

from __future__ import annotations

import errno
import sys

import pytest

from tdcv2.output.closed_pipe import reader_left


def test_a_broken_pipe_is_a_reader_that_left() -> None:
    assert reader_left(BrokenPipeError(errno.EPIPE, "Broken pipe"))


def test_windows_calls_it_an_invalid_argument(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(sys, "platform", "win32")
    assert reader_left(OSError(errno.EINVAL, "Invalid argument"))


def test_a_file_name_windows_refuses_is_still_an_error(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(sys, "platform", "win32")
    assert not reader_left(OSError(errno.EINVAL, "Invalid argument", "a?b.csv"))


def test_an_invalid_argument_elsewhere_is_an_error(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(sys, "platform", "linux")
    assert not reader_left(OSError(errno.EINVAL, "Invalid argument"))


def test_a_full_disk_is_an_error(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(sys, "platform", "win32")
    assert not reader_left(OSError(errno.ENOSPC, "No space left on device"))
