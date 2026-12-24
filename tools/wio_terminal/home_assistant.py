#!/usr/bin/env python3
"""Home Assistant in Docker for the MQTT broker of mqtt_broker.sh.

  tools/wio_terminal/home_assistant.py start     # first start: creates the login and adds the broker
  tools/wio_terminal/home_assistant.py stop      # keeps the configuration
  tools/wio_terminal/home_assistant.py reset     # stops and deletes the configuration
  tools/wio_terminal/home_assistant.py token     # prints an access token, valid for 30 minutes
  tools/wio_terminal/home_assistant.py entities  # prints the state of the boiler's entities
  tools/wio_terminal/home_assistant.py link      # tells it the address of a restarted broker (mqtt_broker.sh does this)

It listens on 127.0.0.1 only and is separate from a real installation: own configuration (Docker volume
renode-ha-config), own login (renode / renode), no discovery of devices in the network, no cloud account, analytics not switched on. Home Assistant itself
still contacts its project's servers (icons, alerts).
It uses Docker's default bridge: no network, interface or route is added to this machine.
HA_PORT is the port on this machine (default 8123), HA_IMAGE the image, HA_CONTAINER the name of the container,
MQTT_CONTAINER that of the broker.
"""
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request

NAME = os.environ.get("HA_CONTAINER", "renode-ha")
VOLUME = NAME + "-config"
BROKER = os.environ.get("MQTT_CONTAINER", "renode-mqtt")
IMAGE = os.environ.get("HA_IMAGE", "ghcr.io/home-assistant/home-assistant:2026.12.3")
PORT = os.environ.get("HA_PORT", "8123")
URL = f"http://127.0.0.1:{PORT}"
CLIENT_ID = URL + "/"
USER = PASSWORD = "renode"

# default_config is left out on purpose: it brings the discovery of network devices, cloud and analytics
CONFIGURATION = """\
homeassistant:
  name: Renode
  time_zone: {time_zone}
frontend:
config:
history:
logbook:
input_boolean:
input_button:
input_datetime:
input_number:
input_text:
automation: !include automations.yaml
script: !include scripts.yaml
"""


def docker(*args, check=True, stdin=None):
    result = subprocess.run(["docker", *args], input=stdin, capture_output=True, text=True)
    if check and result.returncode != 0:
        sys.exit(f"docker {args[0]}: {result.stderr.strip()}")
    return result


def exists(kind, name):
    return docker(kind, "inspect", name, check=False).returncode == 0


def running(name):
    return docker("container", "inspect", "-f", "{{.State.Running}}", name, check=False).stdout.strip() == "true"


def request(method, path, body=None, token=None, form=False):
    headers = {"Content-Type": "application/x-www-form-urlencoded" if form else "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = None
    if body is not None:
        data = (body if form else json.dumps(body)).encode()
    with urllib.request.urlopen(urllib.request.Request(URL + path, data, headers, method=method), timeout=30) as reply:
        text = reply.read()
    return json.loads(text) if text else None


def token_from_code(code):
    body = f"grant_type=authorization_code&code={code}&client_id={CLIENT_ID}"
    return request("POST", "/auth/token", body, form=True)["access_token"]


def login():
    token = try_login()
    if token is None:
        sys.exit(f"Home Assistant refuses the login {USER} / {PASSWORD}")
    return token


def try_login():
    flow = request("POST", "/auth/login_flow",
                   {"client_id": CLIENT_ID, "handler": ["homeassistant", None], "redirect_uri": CLIENT_ID})
    step = request("POST", "/auth/login_flow/" + flow["flow_id"],
                   {"client_id": CLIENT_ID, "username": USER, "password": PASSWORD})
    if step.get("type") != "create_entry":
        return None
    return token_from_code(step["result"])


def wait_until_up():
    """Returns a token; on the first start it creates the login."""
    for _ in range(120):
        try:
            return onboard(request("GET", "/api/onboarding"))
        except urllib.error.HTTPError as error:
            if error.code != 404:
                raise
            # Either the setup is finished, then the login works, or this part is not loaded yet
            try:
                token = try_login()
            except (OSError, ValueError):
                token = None
            if token:
                return token
        except (OSError, ValueError):
            if not running(NAME):
                sys.exit(f"Home Assistant stopped; docker logs {NAME}")
        time.sleep(0.5)
    sys.exit(f"Home Assistant does not answer; docker logs {NAME}")


def onboard(steps):
    """Returns a token; does what is left of the first-run setup."""
    done = {step["step"]: step["done"] for step in steps}
    if done.get("user", True):
        token = login()
    else:
        reply = request("POST", "/api/onboarding/users", {
            "client_id": CLIENT_ID, "name": "Renode", "username": USER, "password": PASSWORD, "language": "en"})
        token = token_from_code(reply["auth_code"])
    for step, body in (("core_config", {}), ("analytics", {}),
                       ("integration", {"client_id": CLIENT_ID, "redirect_uri": CLIENT_ID})):
        if not done.get(step, True):
            request("POST", "/api/onboarding/" + step, body, token)
    return token


def broker_state(token):
    entries = request("GET", "/api/config/config_entries/entry", token=token)
    return next((entry["state"] for entry in entries if entry["domain"] == "mqtt"), None)


def add_broker(token):
    if broker_state(token) is not None:
        return
    flows = "/api/config/config_entries/flow"
    step = request("POST", flows, {"handler": "mqtt", "show_advanced_options": False}, token)
    if step["type"] == "menu":
        step = request("POST", f"{flows}/{step['flow_id']}", {"next_step_id": "broker"}, token)
    step = request("POST", f"{flows}/{step['flow_id']}", {
        "broker": BROKER, "port": 1883, "protocol": "3.1.1",
        "other_settings": {"set_client_cert": False, "set_ca_cert": "off", "transport": "tcp"}}, token)
    if step["type"] != "create_entry":
        sys.exit(f"Home Assistant refused the broker: {step.get('errors')}")


def broker_address():
    networks = json.loads(docker("container", "inspect", "-f", "{{json .NetworkSettings.Networks}}", BROKER).stdout)
    return networks["bridge"]["IPAddress"]


def link():
    # The default bridge has no name service, so the name of the broker is an entry in /etc/hosts of the container.
    # That file is a mount: it can be written, but not replaced.
    docker("exec", "-i", NAME, "sh", "-c",
           f"grep -v ' {BROKER}$' /etc/hosts > /tmp/hosts; cat >> /tmp/hosts; cat /tmp/hosts > /etc/hosts",
           stdin=f"{broker_address()} {BROKER}\n")


def start():
    if not running(BROKER):
        sys.exit("Start the broker first: tools/wio_terminal/mqtt_broker.sh start")
    if not running(NAME):
        if not exists("volume", VOLUME):
            zone = os.path.realpath("/etc/localtime").partition("zoneinfo/")[2] or "UTC"
            docker("volume", "create", VOLUME)
            docker("run", "--rm", "-i", "-v", VOLUME + ":/config", "--entrypoint", "sh", IMAGE, "-c",
                   "cat > /config/configuration.yaml; echo '[]' > /config/automations.yaml; echo '{}' > /config/scripts.yaml",
                   stdin=CONFIGURATION.format(time_zone=zone))
        docker("run", "-d", "--rm", "--name", NAME, "--label", "broker=" + BROKER, "-p", f"127.0.0.1:{PORT}:8123",
               "-v", VOLUME + ":/config", IMAGE)
    link()
    token = wait_until_up()
    add_broker(token)
    for _ in range(120):
        if broker_state(token) == "loaded":
            break
        time.sleep(0.5)
    else:
        sys.exit(f"Home Assistant is up on {URL}, but not connected to the broker: {broker_state(token)}")
    print(f"{URL}  login {USER} / {PASSWORD}")


def stop():
    docker("stop", "-t", "20", NAME, check=False)
    # Docker removes the container (--rm) shortly after it has stopped
    for _ in range(50):
        if not exists("container", NAME):
            return
        time.sleep(0.2)
    sys.exit(f"The container {NAME} is still there")


def entities():
    for state in sorted(request("GET", "/api/states", token=login()), key=lambda s: s["entity_id"]):
        if "wio" in state["entity_id"]:
            print(f"{state['entity_id']:<70} {state['state']}")


def main():
    command = sys.argv[1] if len(sys.argv) == 2 else ""
    if command == "start":
        start()
    elif command == "stop":
        stop()
    elif command == "reset":
        stop()
        docker("volume", "rm", "-f", VOLUME)
    elif command == "link":
        label = docker("container", "inspect", "-f", '{{index .Config.Labels "broker"}}', NAME, check=False)
        if label.stdout.strip() == BROKER:
            link()
    elif command == "token":
        print(login())
    elif command == "entities":
        entities()
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    try:
        main()
    except urllib.error.HTTPError as error:
        sys.exit(f"{error.url}: {error} {error.read().decode(errors='replace')[:300]}")
    except urllib.error.URLError as error:
        sys.exit(f"Home Assistant does not answer on {URL}: {error.reason}")
