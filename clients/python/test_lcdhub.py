"""Checks for clients/python/lcdhub.py (wire format, bounds, error handling)."""
from __future__ import annotations

import builtins
import struct
import time

import lcdhub


def check(ok: bool, description: str) -> None:
    if not ok:
        raise AssertionError(description)
    print(f"PASS: {description}")


def throws(exc_type: type[BaseException], fn) -> bool:
    try:
        fn()
    except exc_type:
        return True
    return False


# ---- string & panel wire helpers ----
packed = lcdhub._pack_str("0416:5302")
text, pos = lcdhub._str(packed, 0)
check(text == "0416:5302" and pos == len(packed), "_pack_str / _str round-trip")
check(throws(ValueError, lambda: lcdhub._pack_str("x" * 65536)), "_pack_str rejects strings over 65535 bytes")

panels_body = struct.pack("<H", 2) + lcdhub._pack_str("a") + struct.pack("<HH", 1280, 480) + lcdhub._pack_str("b") + struct.pack("<HH", 1920, 462)
check(
    lcdhub._parse_panels(panels_body) == [lcdhub.Panel("a", 1280, 480), lcdhub.Panel("b", 1920, 462)],
    "_parse_panels round-trips",
)


# ---- _read validation & framing ----
class FakePipe:
    def __init__(self, writes=None, fail_after_writes: int | None = None):
        self.writes = writes if writes is not None else []
        self.fail_after_writes = fail_after_writes
        self.closed = False

    def fileno(self) -> int:
        return 0

    def write(self, data: bytes) -> int:
        if self.fail_after_writes is not None and len(self.writes) >= self.fail_after_writes:
            raise OSError("write failed")
        self.writes.append(data)
        return len(data)

    def read(self, n: int) -> bytes:
        return b""

    def close(self) -> None:
        self.closed = True


hub = lcdhub.LcdHub("Test")
hub._buffer = struct.pack("<IB", 0, lcdhub.MSG_PANELS)
check(throws(OSError, hub._read), "_read rejects zero message length")

hub._buffer = struct.pack("<IB", lcdhub.MAX_MESSAGE_BYTES + 1, lcdhub.MSG_PANELS)
check(throws(OSError, hub._read), "_read rejects oversized message length")

msg1 = struct.pack("<IB", 3, lcdhub.MSG_STYLE) + b"ab"
msg2 = struct.pack("<IB", 2, lcdhub.MSG_VISIBILITY) + b"z"
hub._buffer = msg1 + msg2
check(hub._read() == (lcdhub.MSG_STYLE, b"ab") and hub._read() == (lcdhub.MSG_VISIBILITY, b"z"),
      "_read decodes back-to-back messages")


# ---- _frame lifetime clamping ----
pipe = FakePipe()
hub._pipe = pipe
hub._frame("p", b"\x01\x02\x03\x04", alert=False, toast=False, lifetime=-5.0)
check(len(pipe.writes) == 1, "_frame with negative lifetime does not crash")
frame_len, frame_kind = struct.unpack_from("<IB", pipe.writes[0])
panel_id, flags_pos = lcdhub._str(pipe.writes[0][5:], 0)
flags = pipe.writes[0][5 + flags_pos]
check(
    frame_kind == lcdhub.MSG_FRAME and panel_id == "p" and (flags & lcdhub.FLAG_LIFETIME) == 0 and frame_len == 1 + flags_pos + 1 + 4,
    "_frame clamps negative lifetime to 0 without FLAG_LIFETIME",
)


# ---- _status remaining lifetime clamping & expiry ----
pipe.writes.clear()
hub._statuses["subms"] = ("almost", lcdhub.INFO, None, time.monotonic() + 0.0002)
hub._status("subms")
check("subms" in hub._statuses and len(pipe.writes) == 1, "sub-millisecond status is kept and sent")
key_read, at = lcdhub._str(pipe.writes[0][5:], 0)
text_read, at = lcdhub._str(pipe.writes[0][5:], at)
level_read, status_flags = struct.unpack_from("<BB", pipe.writes[0][5:], at)
(status_ms,) = struct.unpack_from("<I", pipe.writes[0][5:], at + 2)
check(
    key_read == "subms" and text_read == "almost" and (status_flags & lcdhub.STATUS_LIFETIME) != 0 and status_ms >= 1,
    "sub-millisecond status clamps lifetime to >= 1 ms",
)

pipe.writes.clear()
hub._statuses["old"] = ("gone", lcdhub.WARN, 0x112233, time.monotonic() - 1.0)
hub._status("old")
check("old" not in hub._statuses and len(pipe.writes) == 1, "expired status is removed and withdrawn")
_, at = lcdhub._str(pipe.writes[0][5:], 0)
withdrawn_text, _ = lcdhub._str(pipe.writes[0][5:], at)
check(withdrawn_text == "", "expired status sends empty withdrawal")


# ---- _connect handle cleanup on write failure ----
created_pipes: list[FakePipe] = []
real_open = builtins.open


def fake_open(*args, **kwargs):
    p = FakePipe(fail_after_writes=0)
    created_pipes.append(p)
    return p


builtins.open = fake_open
try:
    h2 = lcdhub.LcdHub("Test")
    ok = h2._connect()
    check(not ok and h2._pipe is None and len(created_pipes) == 1 and created_pipes[0].closed,
          "_connect closes pipe handle if hello write fails")
finally:
    builtins.open = real_open


created_pipes.clear()


def fake_open_fail_status(*args, **kwargs):
    p = FakePipe(fail_after_writes=1)
    created_pipes.append(p)
    return p


builtins.open = fake_open_fail_status
try:
    h3 = lcdhub.LcdHub("Test")
    h3._statuses["k"] = ("v", lcdhub.INFO, None, 0)
    ok = h3._connect()
    check(not ok and h3._pipe is None and len(created_pipes) == 1 and created_pipes[0].closed,
          "_connect returns False and closes pipe if status replay fails")
finally:
    builtins.open = real_open

print("All Python checks passed.")
