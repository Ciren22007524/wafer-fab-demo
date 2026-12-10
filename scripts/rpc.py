"""用本機展示帳號呼叫 RabbitMQ RPC。"""

import argparse
import json
import sys
from pathlib import Path

import pika

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "services" / "common"))
from fabbus import BusError, RpcClient, RpcError  # noqa: E402
from fab import amqp_url  # noqa: E402


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--as", dest="user", required=True, choices=("mes", "dispatch"))
    parser.add_argument("--timeout", type=float, default=10)
    parser.add_argument("--command-id")
    parser.add_argument("target")
    parser.add_argument("operation")
    parser.add_argument("args", nargs="?", default="{}")
    options = parser.parse_args(argv)
    try:
        args = json.loads(options.args)
    except ValueError as error:
        parser.error(f"args 不是有效的 JSON：{error}")
    if not isinstance(args, dict) or not 0 < options.timeout < float("inf"):
        parser.error("args 必須是 JSON 物件，timeout 必須為有限正數")
    client = RpcClient(amqp_url(options.user), "rpc-cli", timeout=options.timeout)
    try:
        result = client.call(options.target, options.operation, args, command_id=options.command_id)
    except RpcError as error:
        print(json.dumps({"ok": False, "error": error.error, "detail": error.detail}, ensure_ascii=False), file=sys.stderr)
        return 1
    except (BusError, OSError, pika.exceptions.AMQPError) as error:
        print(str(error), file=sys.stderr)
        return 1
    finally:
        client.close()
    print(json.dumps({"ok": True, "result": result}, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
