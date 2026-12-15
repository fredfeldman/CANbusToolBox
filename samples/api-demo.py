"""Talks to a running CANbus Tool Box through its integration API.

Start the server first, in the app (Integration tab, Start) or from the command line:

    cantoolbox serve --device virtual:demo --dbc samples/demo.dbc --socketcand-port 29536

then run:  python samples/api-demo.py
Only the standard library is needed. The python-can part runs if python-can is installed (pip install python-can).
The token is read from CTB_TOKEN, or from %APPDATA%\\CANbusToolBox\\api-token.
"""

import json
import os
import urllib.error
import urllib.request

BASE = os.environ.get("CTB_URL", "http://127.0.0.1:47800/api/v1")


def token():
    if os.environ.get("CTB_TOKEN"):
        return os.environ["CTB_TOKEN"]
    path = os.path.join(os.environ.get("APPDATA", ""), "CANbusToolBox", "api-token")
    with open(path, encoding="ascii") as f:
        return f.read().strip()


TOKEN = token()


def call(method, path, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(BASE + path, data=data, method=method)
    request.add_header("Authorization", "Bearer " + TOKEN)
    if data is not None:
        request.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            text = response.read()
            return json.loads(text) if text else None
    except urllib.error.HTTPError as e:
        problem = json.loads(e.read() or b"{}")
        raise RuntimeError(f"{e.code}: {problem.get('detail', e.reason)}") from None


status = call("GET", "/status")
print(f"Permission {status['permission']}, {len(status['channels'])} channel(s), {status['traceFrames']} frames in the trace")
for ch in status["channels"]:
    print(f"  channel {ch['channel']}: {ch['device']}")

# The latest frames with ID 0C0, decoded with the loaded database.
for f in call("GET", "/frames?filter=0C0&limit=3")["frames"]:
    print(f"  {f['text']}  {f.get('name') or ''}")

# Signal values, by message.signal or by signal name alone.
for v in call("GET", "/signals?names=EngineSpeed,CoolantTemp"):
    print(f"  {v['message']}.{v['signal']} = {v['text']}")

# Send a frame (needs the transmit permission) and ask the demo ECU for its VIN over UDS.
print(call("POST", "/channels/1/frames", {"frame": "123#1122334455667788"}))
vin = call("POST", "/uds", {"channel": 1, "request": "22 F1 90"})
print(f"  VIN answer: {vin['response']}")

# Errors come back as problem details: here, an ECUReset is never allowed.
try:
    call("POST", "/uds", {"channel": 1, "request": "11 01"})
except RuntimeError as e:
    print(f"  refused as expected: {e}")

# The same channels as a socketcand bus, through python-can.
try:
    import can
except ImportError:
    print("python-can is not installed: skipping the socketcand part")
else:
    with can.Bus(interface="socketcand", host="127.0.0.1", port=29536, channel="can0") as bus:
        for _ in range(3):
            msg = bus.recv(timeout=2)
            print(f"  python-can: {msg}")
        bus.send(can.Message(arbitration_id=0x321, data=[1, 2, 3], is_extended_id=False))
