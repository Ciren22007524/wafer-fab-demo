"""開發用的 MQTT broker（amqtt，純 Python）：沒有 Docker／Mosquitto 時用來在本機跑完整流程。

    poetry run python services/fdc/dev_broker.py [--port 1883]

只綁 127.0.0.1、允許匿名連線，不要拿來對外。測試也用這個啟動暫時的 broker。
"""
import argparse
import asyncio
import threading

from amqtt.broker import Broker


def config(port):
    return {
        "listeners": {"default": {"type": "tcp", "bind": f"127.0.0.1:{port}"}},
        "plugins": {"amqtt.plugins.authentication.AnonymousAuthPlugin": {"allow_anonymous": True}},
    }


class BackgroundBroker:
    """在背景執行緒跑 broker，給測試用：with BackgroundBroker(port): ..."""

    def __init__(self, port):
        self.port = port
        self._loop = asyncio.new_event_loop()
        self._ready = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._broker = None

    def _run(self):
        asyncio.set_event_loop(self._loop)

        async def start():
            self._broker = Broker(config(self.port))
            await self._broker.start()
            self._ready.set()

        self._loop.run_until_complete(start())
        self._loop.run_forever()

    def __enter__(self):
        self._thread.start()
        if not self._ready.wait(10):
            raise RuntimeError("broker 沒有在 10 秒內啟動")
        return self

    def __exit__(self, *exc):
        asyncio.run_coroutine_threadsafe(self._broker.shutdown(), self._loop).result(10)
        self._loop.call_soon_threadsafe(self._loop.stop)
        self._thread.join(10)


async def serve(port):
    broker = Broker(config(port))
    await broker.start()
    print(f"MQTT broker 在 127.0.0.1:{port}，Ctrl+C 結束")
    try:
        await asyncio.Event().wait()
    finally:
        await broker.shutdown()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--port", type=int, default=1883)
    try:
        asyncio.run(serve(parser.parse_args().port))
    except KeyboardInterrupt:
        pass
