"""Assert a Bot Framework-shaped message without a bearer is rejected at the HTTP boundary.

Usage: python tests/probes/check_message_auth.py http://127.0.0.1:PORT
The synthetic callback uses a loopback discard port and cannot reach a real bot service.
"""
import json
import sys
import time
import urllib.error
import urllib.request

base = sys.argv[1].rstrip("/")
for attempt in range(12):
    try:
        with urllib.request.urlopen(base + "/api/health", timeout=2) as health:
            if health.status == 200:
                break
    except (urllib.error.URLError, ConnectionError):
        pass
    time.sleep(1)
else:
    raise SystemExit("FAIL: health endpoint did not start within the timeout")
activity = {
    "type": "message",
    "id": "unauth-auth-regression",
    "channelId": "webchat",
    "from": {"id": "synthetic-probe"},
    "recipient": {"id": "bot"},
    "conversation": {"id": "synthetic-probe"},
    "serviceUrl": "https://127.0.0.1:9/",
    "text": "probe",
}
request = urllib.request.Request(
    base + "/api/messages",
    data=json.dumps(activity).encode(),
    headers={"Content-Type": "application/json"},
    method="POST",
)
try:
    with urllib.request.urlopen(request, timeout=8) as response:
        status = response.status
except urllib.error.HTTPError as error:
    status = error.code
print("unauthenticated_bot_activity_status", status)
if status not in (401, 403):
    raise SystemExit("FAIL: Bot endpoint accepted or processed a bearerless activity")
print("PASS: Bot endpoint rejected bearerless activity")
