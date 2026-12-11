"""RouteLab's private UTF-8 JSON-lines bridge to a USB-connected iPhone."""
import asyncio
import json
import math
import sys
from contextlib import AsyncExitStack

from pymobiledevice3 import usbmux


def emit(kind, **values):
    print(json.dumps({"kind": kind, **values}, ensure_ascii=True), flush=True)


async def devices():
    try:
        connected = await asyncio.wait_for(usbmux.list_devices(), 8)
    except (OSError, asyncio.TimeoutError) as exc:
        raise RuntimeError("无法连接 Apple USB 服务。请安装或修复 Windows 版 iTunes 的 Apple Mobile Device Service，然后重新检测。") from exc
    return sorted({item.serial for item in connected if item.is_usb})


async def serve(location, read_line, check_usb=None):
    dirty = False
    try:
        while line := await read_line():
            message = json.loads(line)
            if message["op"] in ("restore", "clear"):
                await asyncio.wait_for(location.clear(), 8)
                dirty = False
                emit("cleared")
                if message["op"] == "clear":
                    return
                continue
            if message["op"] == "ping" and check_usb is not None:
                await asyncio.wait_for(check_usb(), 8)
                emit("alive")
                continue
            if message["op"] != "set":
                raise ValueError("未知的 iPhone 定位命令。")
            lat, lon = message["lat"], message["lon"]
            if not (math.isfinite(lat) and abs(lat) <= 90 and math.isfinite(lon) and abs(lon) <= 180):
                raise ValueError("iPhone 经纬度超出范围。")
            dirty = True
            await asyncio.wait_for(location.set(lat, lon), 8)
            emit("sent")
    finally:
        if dirty:
            await asyncio.wait_for(location.clear(), 8)


async def session(serial):
    from pymobiledevice3.exceptions import AlreadyMountedError, FatalPairingError, PairingError
    from pymobiledevice3.lockdown import create_using_usbmux
    from pymobiledevice3.remote.userspace_tunnel import UserspaceRsdTunnel
    from pymobiledevice3.services.amfi import AmfiService
    from pymobiledevice3.services.dvt.instruments.dvt_provider import DvtProvider
    from pymobiledevice3.services.dvt.instruments.location_simulation import LocationSimulation
    from pymobiledevice3.services.mobile_image_mounter import auto_mount

    if serial not in await devices():
        raise RuntimeError("所选 iPhone 已断开。请用数据线重新连接原设备。")
    emit("status", message="请解锁 iPhone，如出现提示，请点“信任”并输入手机密码。")
    async with AsyncExitStack() as stack:
        lockdown = await create_using_usbmux(serial=serial, connection_type="USB", autopair=False)
        stack.push_async_callback(lockdown.close)
        if not lockdown.product_type.startswith("iPhone") or tuple(map(int, lockdown.product_version.split(".")[:2])) < (17, 4):
            raise RuntimeError("请选择 iOS 17.4 或更高版本的 iPhone。")
        if not lockdown.paired:
            try:
                await lockdown.pair(timeout=90)
                if not await lockdown.validate_pairing():
                    raise FatalPairingError()
            except (PairingError, FatalPairingError) as exc:
                raise RuntimeError("请解锁 iPhone 并在弹窗中选择“信任这台电脑”。") from exc
        if not await lockdown.get_developer_mode_status():
            try:
                await AmfiService(lockdown).reveal_developer_mode_option_in_ui()
            finally:
                raise RuntimeError("请在 iPhone 的“设置 → 隐私与安全性 → 开发者模式”中开启开关，按提示重启并确认启用，然后重新连接。")
        emit("status", message="正在通过 USB 打开 iPhone 开发者定位服务…")
        def tunnel():
            return UserspaceRsdTunnel(serial=serial, autopair=False, remotepairing_fallback=False)

        first_tunnel = tunnel()
        rsd = await first_tunnel.aopen()
        stack.push_async_callback(first_tunnel.aclose)
        if DvtProvider.RSD_SERVICE_NAME not in rsd.peer_info["Services"]:
            await first_tunnel.aclose()
            emit("status", message="正在准备 iPhone 开发者镜像。首次使用可能需要联网下载及 Apple 个性化签名，请保持连接。")
            try:
                await auto_mount(lockdown)
            except AlreadyMountedError:
                pass
            rsd = await stack.enter_async_context(tunnel())
        dvt = await stack.enter_async_context(DvtProvider(rsd))
        location = await stack.enter_async_context(LocationSimulation(dvt))
        # Confirm the original USB lockdown connection survived tunnel setup.
        async def check_usb():
            await lockdown.get_value(key="ProductVersion")

        await check_usb()
        emit("ready", name=lockdown.display_name or "iPhone", code=lockdown.product_type,
             version=lockdown.product_version)
        await serve(location, lambda: asyncio.to_thread(sys.stdin.buffer.readline), check_usb)


async def main():
    if sys.argv[1:] == ["list"]:
        emit("devices", devices=await devices())
    elif len(sys.argv) == 3 and sys.argv[1] == "session":
        await session(sys.argv[2])
    else:
        raise ValueError("无效的 iPhone 连接参数。")


if __name__ == "__main__":
    try:
        asyncio.run(main(), loop_factory=asyncio.SelectorEventLoop if sys.platform == "win32" else None)
    except Exception as error:
        emit("error", message=str(error) or type(error).__name__)
        sys.exit(1)
