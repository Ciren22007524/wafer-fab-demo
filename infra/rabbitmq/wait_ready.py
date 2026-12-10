"""等 RabbitMQ 就緒：用只看的帳號 dashboard 登入 vhost /fab，登得進去表示 broker 起來了、definitions.json 也載入了。

    python infra/rabbitmq/wait_ready.py [--host 127.0.0.1] [--timeout 60]
"""
import argparse
import sys
import time

import pika


def ready(host, port=5672, user="dashboard", password="dashboard-demo-password"):
    try:
        connection = pika.BlockingConnection(pika.URLParameters(
            f"amqp://{user}:{password}@{host}:{port}/%2Ffab?connection_attempts=1&socket_timeout=2"))
        connection.close()
        return True
    except Exception:  # noqa: BLE001（還沒好）
        return False


def main(argv=None):
    parser = argparse.ArgumentParser(description="等 RabbitMQ 就緒")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--timeout", type=float, default=60)
    args = parser.parse_args(argv)
    deadline = time.monotonic() + args.timeout
    while time.monotonic() < deadline:
        if ready(args.host):
            print("RabbitMQ ready")
            return 0
        time.sleep(1)
    print(f"RabbitMQ not ready after {args.timeout:g} s", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
