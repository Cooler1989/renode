#!/usr/bin/env bash
# MQTT broker in Docker for firmware running in Renode. Reachable from this machine only (127.0.0.1), anonymous,
# nothing is kept after stop. The emulated Wi-Fi coprocessor sends every connection of the firmware to 127.0.0.1.
#
#   tools/wio_terminal/mqtt_broker.sh start              # prints the port
#   tools/wio_terminal/mqtt_broker.sh watch [topic]      # prints all messages, default topic '#'
#   tools/wio_terminal/mqtt_broker.sh get <topic> [s]    # prints one message and exits, waits up to s seconds (10)
#   tools/wio_terminal/mqtt_broker.sh pub <topic> <payload>
#   tools/wio_terminal/mqtt_broker.sh port | stop
#
# MQTT_PORT is the port on this machine (default 1883, 0 = any free one); if it is not 1883, tell the emulator:
#   sysbus.sercom0.rtl8720 MapPort 1883 <port>
# MQTT_CONTAINER is the name of the container (default renode-mqtt).
set -euo pipefail
NAME="${MQTT_CONTAINER:-renode-mqtt}"
PORT="${MQTT_PORT:-1883}"
IMAGE=eclipse-mosquitto:2

port() {
    docker port "$NAME" 1883/tcp | sed -n 's/^127\.0\.0\.1://p'
}

case "${1:-}" in
    start)
        [ "$PORT" = 0 ] && PORT=
        docker run -d --rm --name "$NAME" -p "127.0.0.1:$PORT:1883" "$IMAGE" mosquitto -c /mosquitto-no-auth.conf > /dev/null
        # home_assistant.py reaches the broker through this network
        if docker network inspect renode > /dev/null 2>&1; then docker network connect renode "$NAME"; fi
        for _ in $(seq 50); do
            if docker exec "$NAME" mosquitto_pub -t renode/ready -m 1 2> /dev/null; then
                port
                exit 0
            fi
            sleep 0.1
        done
        echo "The broker does not answer; docker logs $NAME" >&2
        exit 1
        ;;
    watch) exec docker exec "$NAME" mosquitto_sub -v -t "${2:-#}" ;;
    get) exec docker exec "$NAME" mosquitto_sub -C 1 -W "${3:-10}" -t "$2" ;;
    pub) exec docker exec "$NAME" mosquitto_pub -t "$2" -m "$3" ;;
    port) port ;;
    stop) docker stop -t 2 "$NAME" > /dev/null ;;
    *)
        sed -n '2,/^set /p' "$0" | sed '$d; s/^# \{0,1\}//' >&2
        exit 2
        ;;
esac
