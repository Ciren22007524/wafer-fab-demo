"""產生 RabbitMQ 的拓樸與帳號設定 definitions.json（見 docs/adr/0001-rabbitmq-message-bus.md）。

    python infra/rabbitmq/build_definitions.py          # 重新產生 definitions.json
    python infra/rabbitmq/build_definitions.py --check  # 只檢查 definitions.json 是否和這裡一致（CI 用）

拓樸只在這裡定義：exchange、queue、binding、帳號、權限。broker 啟動時載入 definitions.json，
各服務只做被動宣告（檢查存在），沒有 configure 權限，不會自己建立或改掉拓樸。

密碼是展示用的固定值（和 README 裡的 demo token 一樣只綁 127.0.0.1）。為了讓產生的檔案每次都一樣，
雜湊的 salt 由帳號名稱推導；正式部署要換成自己的密碼與隨機 salt。
"""
import argparse
import base64
import hashlib
import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
OUTPUT = HERE / "definitions.json"
VHOST = "/fab"

# ---------- 帳號 ----------

DEMO_PASSWORDS = {
    "fab-admin": "fab-admin-demo-password",
    "eap": "eap-demo-password",
    "fdc": "fdc-demo-password",
    "yield": "yield-demo-password",
    "r2r": "r2r-demo-password",
    "mes": "mes-demo-password",
    "dispatch": "dispatch-demo-password",
    "dashboard": "dashboard-demo-password",
    "mcp": "mcp-demo-password",
    "launcher": "launcher-demo-password",
}

# 只看的帳號（儀表板、MCP）：伺服器命名的 exclusive queue（amq.gen-…）綁到 fab.events、fab.status
VIEWER = {"configure": r"^amq\.gen-.*", "write": r"^amq\.gen-.*", "read": r"^(amq\.gen-.*|fab\.events|fab\.status|fab\.trace)$"}

# 一般權限：configure／write／read 是對 exchange、queue 名稱的正規表示式。
# 發布要 exchange 的 write；consume 要 queue 的 read；RPC 回覆經預設 exchange（amq.default），要它的 write。
PERMISSIONS = {
    "fab-admin": {"configure": ".*", "write": ".*", "read": ".*"},
    "eap": {"configure": "^$", "write": r"^(fab\.events|fab\.trace|fab\.status|amq\.default)$", "read": r"^eap\..*\.commands$"},
    "fdc": {"configure": "^$", "write": r"^(fab\.events|fab\.status|mes\.requests)$", "read": r"^fdc\..*"},
    "yield": {"configure": "^$", "write": r"^(fab\.events|fab\.status|mes\.requests)$", "read": r"^yield\..*"},
    "r2r": {"configure": "^$", "write": r"^(fab\.events|fab\.status|mes\.requests|fab\.rpc|amq\.default)$", "read": r"^r2r\..*"},
    "mes": {"configure": "^$", "write": r"^(fab\.status|fab\.rpc|amq\.default)$", "read": r"^mes\..*"},
    "dispatch": {"configure": "^$", "write": r"^(fab\.events|fab\.status|fab\.rpc)$", "read": "^$"},
    "dashboard": VIEWER,
    "mcp": VIEWER,
    "launcher": VIEWER,  # scripts/fab.py 看心跳判斷服務就緒
}

# topic 權限：對 topic exchange 的 routing key 的正規表示式（write 是發布時檢查，read 是 bind 時檢查）。
# 限制每個帳號只能用自己的來源名稱發事件、送批次訊號、心跳，只能呼叫允許的 RPC。
ANY = ".*"
NOTHING = "^$"


def own(source):
    return {
        "fab.events": {"write": rf"^{source}\.", "read": NOTHING},
        # 心跳：服務名稱，或 {服務}.{實例}（例如 eap.ETCH-DEMO-01，每台機台一個 EAP）
        "fab.status": {"write": rf"^{source}(\.[^.]+)?$", "read": NOTHING},
    }


TOPIC_PERMISSIONS = {
    "eap": {**own("eap"), "fab.trace": {"write": r"^eap\.", "read": NOTHING}},
    "fdc": {**own("fdc"), "mes.requests": {"write": r"^lot-signal\.fdc$", "read": NOTHING}},
    "yield": {**own("yield"), "mes.requests": {"write": r"^lot-signal\.yield$", "read": NOTHING}},
    "r2r": {**own("r2r"), "mes.requests": {"write": r"^lot-signal\.r2r$", "read": NOTHING},
            "fab.rpc": {"write": r"^eap\..*\.commands$", "read": NOTHING}},
    "mes": {"fab.status": {"write": r"^mes(\.[^.]+)?$", "read": NOTHING},
            "fab.rpc": {"write": r"^(eap\..*\.commands|r2r\.rpc)$", "read": NOTHING}},
    "dispatch": {**own("dispatch"), "fab.rpc": {"write": r"^(mes\.rpc|r2r\.rpc)$", "read": NOTHING}},
    "dashboard": {"fab.events": {"write": NOTHING, "read": ANY}, "fab.trace": {"write": NOTHING, "read": ANY}, "fab.status": {"write": NOTHING, "read": ANY}},
    "mcp": {"fab.events": {"write": NOTHING, "read": ANY}, "fab.status": {"write": NOTHING, "read": ANY}},
    "launcher": {"fab.status": {"write": NOTHING, "read": ANY}},
}

# ---------- 拓樸 ----------

EXCHANGES = [
    # ① 事件：routing key {source}.{area}.{equipmentId}；沒有任何 queue 收的訊息轉到 fab.unrouted
    ("fab.events", "topic", {"alternate-exchange": "fab.unrouted"}),
    ("fab.unrouted", "fanout", {}),
    # 感測訊號（資料量大，和事件分開）：routing key eap.{area}.{equipmentId}
    ("fab.trace", "topic", {}),
    # ② 送給 MES 的批次訊號：routing key lot-signal.{source}
    ("mes.requests", "topic", {}),
    # ③ RPC 請求：routing key = 目標 queue 名稱
    ("fab.rpc", "topic", {}),
    # 心跳：routing key {service}
    ("fab.status", "topic", {}),
    # 處理不了的訊息：routing key = 原本的 queue 名稱
    ("fab.dead", "direct", {}),
]

EQUIPMENT = ["ETCH-DEMO-01", "ETCH-DEMO-02"]
DELIVERY_LIMIT = 5  # 同一筆訊息處理失敗（nack）超過幾次就進 dead-letter


def consumer_queue(name, exchange, keys, single_active=True):
    """要保證送到的 queue：quorum、失敗太多次進 {name}.dead。"""
    arguments = {"x-queue-type": "quorum", "x-delivery-limit": DELIVERY_LIMIT,
                 "x-dead-letter-exchange": "fab.dead", "x-dead-letter-routing-key": name}
    if single_active:
        arguments["x-single-active-consumer"] = True  # 多開一份當熱備援，同時只有一個在收，順序不亂
    return {"name": name, "arguments": arguments, "bindings": [(exchange, key) for key in keys], "dead_letter": True}


def rpc_queue(name):
    """RPC 請求：請求帶 expiration，過期由 broker 丟掉，不進 dead-letter。"""
    return {"name": name, "arguments": {"x-queue-type": "quorum"}, "bindings": [("fab.rpc", name)], "dead_letter": False}


QUEUES = [
    # ① 每個需要機台事件的服務一個 queue
    consumer_queue("fdc.eap-events", "fab.events", ["eap.#"]),
    consumer_queue("yield.eap-events", "fab.events", ["eap.#"]),
    consumer_queue("r2r.eap-events", "fab.events", ["eap.#"]),
    consumer_queue("mes.eap-events", "fab.events", ["eap.#"]),
    # FDC 的感測訊號：只留最近 2 萬則（約 150 片），FDC 停很久時丟最舊的，不讓磁碟滿
    {"name": "fdc.trace", "arguments": {"x-queue-type": "quorum", "x-delivery-limit": DELIVERY_LIMIT, "x-max-length": 20_000,
                                        "x-overflow": "drop-head", "x-single-active-consumer": True},
     "bindings": [("fab.trace", "eap.#")], "dead_letter": False},
    # ② 所有來源的批次訊號進同一個 queue
    consumer_queue("mes.lot-signals", "mes.requests", ["lot-signal.*"]),
    # ③ RPC
    *[rpc_queue(f"eap.{equipment}.commands") for equipment in EQUIPMENT],
    rpc_queue("r2r.rpc"),
    rpc_queue("mes.rpc"),
    # 沒有路由到任何 queue 的事件，留最近 1 萬筆給人查
    {"name": "fab.unrouted", "arguments": {"x-queue-type": "quorum", "x-max-length": 10_000, "x-overflow": "drop-head"},
     "bindings": [("fab.unrouted", "")], "dead_letter": False},
]


# ---------- 產生 ----------

def password_hash(user, password):
    """RabbitMQ 的 rabbit_password_hashing_sha256：base64(salt + sha256(salt + password))，salt 4 bytes。"""
    salt = hashlib.sha256(f"etch-eap-ees-demo:{user}".encode()).digest()[:4]
    return base64.b64encode(salt + hashlib.sha256(salt + password.encode()).digest()).decode()


def build():
    users = [{"name": user, "password_hash": password_hash(user, password),
              "hashing_algorithm": "rabbit_password_hashing_sha256",
              "tags": ["administrator"] if user == "fab-admin" else []}
             for user, password in DEMO_PASSWORDS.items()]
    permissions = [{"user": user, "vhost": VHOST, **rules} for user, rules in PERMISSIONS.items()]
    topic_permissions = [{"user": user, "vhost": VHOST, "exchange": exchange, **rules}
                         for user, exchanges in TOPIC_PERMISSIONS.items() for exchange, rules in exchanges.items()]
    exchanges = [{"name": name, "vhost": VHOST, "type": kind, "durable": True, "auto_delete": False, "internal": False,
                  "arguments": arguments} for name, kind, arguments in EXCHANGES]
    queues, bindings = [], []
    for queue in QUEUES:
        queues.append({"name": queue["name"], "vhost": VHOST, "durable": True, "auto_delete": False,
                       "arguments": queue["arguments"]})
        for exchange, key in queue["bindings"]:
            bindings.append({"source": exchange, "vhost": VHOST, "destination": queue["name"],
                             "destination_type": "queue", "routing_key": key, "arguments": {}})
        if queue["dead_letter"]:
            dead = f"{queue['name']}.dead"
            queues.append({"name": dead, "vhost": VHOST, "durable": True, "auto_delete": False,
                           "arguments": {"x-queue-type": "quorum"}})
            bindings.append({"source": "fab.dead", "vhost": VHOST, "destination": dead,
                             "destination_type": "queue", "routing_key": queue["name"], "arguments": {}})
    return {
        "users": users,
        "vhosts": [{"name": VHOST}],
        "permissions": permissions,
        "topic_permissions": topic_permissions,
        "parameters": [],
        "policies": [],
        "exchanges": exchanges,
        "queues": queues,
        "bindings": bindings,
    }


def render():
    return json.dumps(build(), indent=2, ensure_ascii=False) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--check", action="store_true", help="definitions.json 和這裡不一致就以 exit 1 結束")
    args = parser.parse_args(argv)
    text = render()
    if args.check:
        if not OUTPUT.exists() or OUTPUT.read_text(encoding="utf-8") != text:
            print(f"{OUTPUT.name} 和 {Path(__file__).name} 不一致，請重新產生", file=sys.stderr)
            return 1
        print(f"{OUTPUT.name} 是最新的")
        return 0
    OUTPUT.write_text(text, encoding="utf-8", newline="\n")
    print(f"已寫入 {OUTPUT}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
