"""Checks for the parts of spawn_simobject.py that run without the sim. Run: python test_spawn_simobject.py"""
import ctypes
import os
import sys

sys.path.insert(0, os.path.dirname(__file__))
import spawn_simobject as s

assert ctypes.sizeof(s.InitPosition) == 56  # 6 doubles + 2 DWORDs, per SIMCONNECT_DATA_INITPOSITION
assert s.EXCEPTIONS[22] == "CREATE_OBJECT_FAILED"
assert s.EXCEPTIONS[33] == "OBJECT_OUTSIDE_REALITY_BUBBLE"
assert s.EXCEPTIONS[-1] == "CAMERA_API"

lat, lon = s.point_ahead(51.0, 0.0, 0, 111_320)  # due north: +1 degree latitude, no longitude change
assert abs(lat - 52.0) < 1e-9 and abs(lon) < 1e-12
lat, lon = s.point_ahead(0.0, 10.0, 90, 111_320)  # due east at the equator: +1 degree longitude
assert abs(lat) < 1e-9 and abs(lon - 11.0) < 1e-9

print("ok")
