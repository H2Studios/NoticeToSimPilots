"""Phase 0, question 1: does SimConnect_AICreateSimulatedObject_EX1 place a SimObject in MSFS 2024?

Throwaway test client. Needs 64-bit x64 Python, MSFS 2024 running with a flight loaded,
and SimConnect.dll from the MSFS 2024 SDK.

  python spawn_simobject.py "<container title>" [--ahead 50 | --lat L --lon L] [--alt FEET] [--livery NAME] [--dll PATH]

It spawns one object, checks the sim does not remove it again (the reference project's
"object not retained after create" failure), waits for you to look at it in the sim, then removes it.
Signatures and struct layouts were checked against docs.flightsimulator.com/msfs2024 (SimConnect API reference).
"""
import argparse
import ctypes
import math
import os
import platform
import struct
import sys
import time
from ctypes import wintypes

# shortcut: assumed default SDK install path, not verified; pass --dll or set SIMCONNECT_DLL if yours differs.
DEFAULT_DLL = r"C:\MSFS 2024 SDK\SimConnect SDK\lib\SimConnect.dll"

# SIMCONNECT_RECV_ID values (enum position in the docs)
RECV_EXCEPTION, RECV_QUIT, RECV_EVENT_OBJECT_ADDREMOVE, RECV_SIMOBJECT_DATA, RECV_ASSIGNED_OBJECT_ID = 1, 3, 5, 8, 12
DATATYPE_FLOAT64, PERIOD_ONCE, OBJECT_ID_USER, UNUSED = 4, 1, 0, 0xFFFFFFFF  # OBJECT_ID_USER and UNUSED values are from SimConnect.h
REQ_POSITION, REQ_CREATE, REQ_REMOVE, DEF_POSITION, EVT_REMOVED = 1, 2, 3, 1, 1
WAIT_S, WATCH_S = 10, 5

# SIMCONNECT_EXCEPTION names, index = value
EXCEPTIONS = """NONE ERROR SIZE_MISMATCH UNRECOGNIZED_ID UNOPENED VERSION_MISMATCH TOO_MANY_GROUPS NAME_UNRECOGNIZED
TOO_MANY_EVENT_NAMES EVENT_ID_DUPLICATE TOO_MANY_MAPS TOO_MANY_OBJECTS TOO_MANY_REQUESTS WEATHER_INVALID_PORT
WEATHER_INVALID_METAR WEATHER_UNABLE_TO_GET_OBSERVATION WEATHER_UNABLE_TO_CREATE_STATION WEATHER_UNABLE_TO_REMOVE_STATION
INVALID_DATA_TYPE INVALID_DATA_SIZE DATA_ERROR INVALID_ARRAY CREATE_OBJECT_FAILED LOAD_FLIGHTPLAN_FAILED
OPERATION_INVALID_FOR_OBJECT_TYPE ILLEGAL_OPERATION ALREADY_SUBSCRIBED INVALID_ENUM DEFINITION_ERROR DUPLICATE_ID DATUM_ID
OUT_OF_BOUNDS ALREADY_CREATED OBJECT_OUTSIDE_REALITY_BUBBLE OBJECT_CONTAINER OBJECT_AI OBJECT_ATC OBJECT_SCHEDULE
JETWAY_DATA ACTION_NOT_FOUND NOT_AN_ACTION INCORRECT_ACTION_PARAMS GET_INPUT_EVENT_FAILED SET_INPUT_EVENT_FAILED
EVENT_NAME_RESERVED INTERNAL CAMERA_API""".split()


class InitPosition(ctypes.Structure):  # SIMCONNECT_DATA_INITPOSITION; altitude in feet
    _pack_ = 1
    _fields_ = [(n, ctypes.c_double) for n in ("lat", "lon", "alt", "pitch", "bank", "heading")] + [
        ("on_ground", wintypes.DWORD), ("airspeed", wintypes.DWORD)]


def point_ahead(lat, lon, heading_deg, metres):
    # shortcut: flat-earth approximation, fine for tens of metres; use real geodesy for NOTAM placement.
    d, h = metres / 111_320, math.radians(heading_deg)
    return lat + d * math.cos(h), lon + d * math.sin(h) / math.cos(math.radians(lat))


def load_simconnect(path):
    dll = path or os.environ.get("SIMCONNECT_DLL") or DEFAULT_DLL
    try:
        sc = ctypes.WinDLL(dll)
    except OSError as e:
        sys.exit(f"Cannot load {dll}: {e}\nSimConnect.dll is 64-bit x64 and this Python is {platform.machine()}. "
                 "Use x64 Python, and pass --dll if the SDK is installed elsewhere.")
    if not hasattr(sc, "SimConnect_AICreateSimulatedObject_EX1"):
        sys.exit(f"{dll} has no SimConnect_AICreateSimulatedObject_EX1. It is probably an MSFS 2020 SimConnect.dll "
                 "(for example the one bundled with python-SimConnect). Use the one from the MSFS 2024 SDK.")
    H, DW, S = ctypes.c_void_p, wintypes.DWORD, ctypes.c_char_p
    sc.SimConnect_Open.argtypes = [ctypes.POINTER(H), S, wintypes.HWND, DW, wintypes.HANDLE, DW]
    sc.SimConnect_Close.argtypes = [H]
    sc.SimConnect_GetNextDispatch.argtypes = [H, ctypes.POINTER(H), ctypes.POINTER(DW)]
    sc.SimConnect_AddToDataDefinition.argtypes = [H, DW, S, S, DW, ctypes.c_float, DW]
    sc.SimConnect_RequestDataOnSimObject.argtypes = [H, DW, DW, DW, DW, DW, DW, DW, DW]
    sc.SimConnect_SubscribeToSystemEvent.argtypes = [H, DW, S]
    sc.SimConnect_AICreateSimulatedObject_EX1.argtypes = [H, S, S, InitPosition, DW]
    sc.SimConnect_AIRemoveObject.argtypes = [H, DW, DW]
    return sc


def ok(hr, what):
    if hr != 0:
        sys.exit(f"{what} failed: HRESULT 0x{hr & 0xFFFFFFFF:08X}")


def messages(sc, h, seconds):
    """Yield (recv_id, raw bytes) for `seconds`; print every sim exception on the way."""
    end = time.time() + seconds
    while time.time() < end:
        p, n = ctypes.c_void_p(), wintypes.DWORD()
        if sc.SimConnect_GetNextDispatch(h, ctypes.byref(p), ctypes.byref(n)) == 0 and p.value:
            buf = ctypes.string_at(p.value, n.value)
            rid = struct.unpack_from("<I", buf, 8)[0]
            if rid == RECV_EXCEPTION:
                code = struct.unpack_from("<I", buf, 12)[0]
                print(f"  sim exception: {EXCEPTIONS[code] if code < len(EXCEPTIONS) else code}")
            yield rid, buf
        else:
            time.sleep(0.02)


def removed(buf, obj):  # ObjectRemoved system event for this object
    return struct.unpack_from("<2I", buf, 16) == (EVT_REMOVED, obj)


def user_position(sc, h):
    for name in (b"PLANE LATITUDE", b"PLANE LONGITUDE", b"PLANE HEADING DEGREES TRUE"):
        ok(sc.SimConnect_AddToDataDefinition(h, DEF_POSITION, name, b"degrees", DATATYPE_FLOAT64, 0, UNUSED), "AddToDataDefinition")
    ok(sc.SimConnect_RequestDataOnSimObject(h, REQ_POSITION, DEF_POSITION, OBJECT_ID_USER, PERIOD_ONCE, 0, 0, 0, 0), "RequestDataOnSimObject")
    for rid, buf in messages(sc, h, WAIT_S):
        if rid == RECV_SIMOBJECT_DATA:
            return struct.unpack_from("<3d", buf, 40)  # data starts at SIMCONNECT_RECV_SIMOBJECT_DATA.dwData
    sys.exit(f"No aircraft position within {WAIT_S} s. Load a flight, or pass --lat and --lon.")


def run(sc, h, a):
    hdg = 0.0
    if a.lat is None:
        ulat, ulon, hdg = user_position(sc, h)
        a.lat, a.lon = point_ahead(ulat, ulon, hdg, a.ahead)
    ok(sc.SimConnect_SubscribeToSystemEvent(h, EVT_REMOVED, b"ObjectRemoved"), "SubscribeToSystemEvent")
    pos = InitPosition(a.lat, a.lon, a.alt, 0, 0, hdg, 1, 0)  # on_ground=1
    ok(sc.SimConnect_AICreateSimulatedObject_EX1(h, a.title.encode(), a.livery.encode(), pos, REQ_CREATE), "AICreateSimulatedObject_EX1")
    print(f"Requested '{a.title}' at {a.lat:.6f}, {a.lon:.6f}, {a.alt} ft, on ground")

    obj = None
    for rid, buf in messages(sc, h, WAIT_S):
        if rid == RECV_EXCEPTION:
            sys.exit("RESULT: FAIL - the sim rejected the create call (exception above). "
                     "OBJECT_OUTSIDE_REALITY_BUBBLE means the position is too far from the aircraft.")
        if rid == RECV_ASSIGNED_OBJECT_ID and struct.unpack_from("<I", buf, 12)[0] == REQ_CREATE:
            obj = struct.unpack_from("<I", buf, 16)[0]
            break
    if obj is None:
        sys.exit(f"RESULT: FAIL - no object ID or exception within {WAIT_S} s.")

    print(f"Sim assigned object ID {obj}. Watching {WATCH_S} s for the sim removing it again...")
    if any(rid == RECV_EVENT_OBJECT_ADDREMOVE and removed(buf, obj) for rid, buf in messages(sc, h, WATCH_S)):
        sys.exit("RESULT: FAIL - the sim created the object then removed it (not retained).")
    print(f"RESULT: the sim accepted the object and kept it for {WATCH_S} s. Now look in the sim: is it visible at the spot, "
          "on the ground, the right way up? Write down what you see.")
    input("Press Enter to remove it... ")
    ok(sc.SimConnect_AIRemoveObject(h, obj, REQ_REMOVE), "AIRemoveObject")
    gone = any(rid == RECV_EVENT_OBJECT_ADDREMOVE and removed(buf, obj) for rid, buf in messages(sc, h, 3))
    print("Removal confirmed by the sim." if gone else "No removal event seen within 3 s; check the sim.")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("title", help="container title: the title= value in the SimObject's aircraft.cfg / preset")
    p.add_argument("--livery", default="", help="livery name or folder, modular SimObjects only")
    p.add_argument("--lat", type=float)
    p.add_argument("--lon", type=float)
    p.add_argument("--ahead", type=float, default=50, help="metres ahead of the user aircraft when --lat/--lon are not given")
    p.add_argument("--alt", type=float, default=0, help="altitude in feet (research question 6: does 0 stay on terrain?)")
    p.add_argument("--dll", help="path to the MSFS 2024 SDK SimConnect.dll")
    a = p.parse_args()
    if (a.lat is None) != (a.lon is None):
        p.error("pass both --lat and --lon, or neither")

    sc = load_simconnect(a.dll)
    h = ctypes.c_void_p()
    ok(sc.SimConnect_Open(ctypes.byref(h), b"NTSP-Phase0", None, 0, None, 0), "SimConnect_Open (is MSFS 2024 running with a flight loaded?)")
    try:
        run(sc, h, a)
    finally:
        sc.SimConnect_Close(h)


if __name__ == "__main__":
    main()
