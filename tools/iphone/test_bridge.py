import contextlib
import io
import json
import unittest
from unittest.mock import AsyncMock

from bridge import serve


class LocationSessionTests(unittest.IsolatedAsyncioTestCase):
    async def replay(self, location, *commands):
        read = AsyncMock(side_effect=[*(json.dumps(item) for item in commands), b""])
        with contextlib.redirect_stdout(io.StringIO()) as output:
            await serve(location, read)
        return [json.loads(line)["kind"] for line in output.getvalue().splitlines()]

    async def test_set_moves_in_wgs84_order_and_explicit_clear_runs_once(self):
        device = AsyncMock()
        replies = await self.replay(device, {"op": "set", "lat": -33.8, "lon": 151.2},
                                    {"op": "set", "lat": -33.7, "lon": 151.2}, {"op": "clear"})
        self.assertEqual(replies, ["sent", "sent", "cleared"])
        self.assertEqual([c.args for c in device.set.await_args_list], [(-33.8, 151.2), (-33.7, 151.2)])
        device.clear.assert_awaited_once()

    async def test_parent_exit_clears_only_after_setting_location(self):
        device = AsyncMock()
        await self.replay(device)
        device.clear.assert_not_awaited()
        await self.replay(device, {"op": "set", "lat": 10, "lon": 20})
        device.clear.assert_awaited_once()

    async def test_failed_update_attempts_recovery(self):
        device = AsyncMock()
        device.set.side_effect = ConnectionError()
        with self.assertRaises(ConnectionError):
            await self.replay(device, {"op": "set", "lat": 10, "lon": 20})
        device.clear.assert_awaited_once()

    async def test_invalid_coordinate_never_sent(self):
        device = AsyncMock()
        with self.assertRaises(ValueError):
            await self.replay(device, {"op": "set", "lat": 30, "lon": 181})
        device.set.assert_not_awaited()

    async def test_restore_after_reconnect_without_route(self):
        device = AsyncMock()
        self.assertEqual(await self.replay(device, {"op": "clear"}), ["cleared"])
        device.set.assert_not_awaited()
        device.clear.assert_awaited_once()

    async def test_restore_during_session_allows_heartbeat_and_more_updates(self):
        device = AsyncMock()
        heartbeat = AsyncMock()
        commands = [
            {"op": "set", "lat": 7, "lon": 8}, {"op": "restore"},
            {"op": "ping"}, {"op": "set", "lat": 9, "lon": 10}, {"op": "clear"},
        ]
        read = AsyncMock(side_effect=[*(json.dumps(item) for item in commands), b""])
        with contextlib.redirect_stdout(io.StringIO()) as output:
            await serve(device, read, heartbeat)
        self.assertEqual([json.loads(line)["kind"] for line in output.getvalue().splitlines()],
                         ["sent", "cleared", "alive", "sent", "cleared"])
        heartbeat.assert_awaited_once()
        self.assertEqual(device.clear.await_count, 2)


if __name__ == "__main__":
    unittest.main()
