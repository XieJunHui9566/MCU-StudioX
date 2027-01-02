# 供受管 IDF 的 Python 3.8/3.11 进程使用。仅补充脚本层策略，不能限制原生扩展。
import os
import sys


def _install():
    env = os.environ
    path = os.path
    project = env["STUDIOX_ESP_PROJECT"]
    sdk = env["STUDIOX_ESP_COMPONENT"]
    home = env["USERPROFILE"]
    policy = path.dirname(__file__)

    def normalize(value):
        return path.normcase(path.abspath(value))

    def roots(values):
        return tuple(normalize(value).rstrip("\\") + "\\" for value in values)

    # 组件已由宿主核对子项、哈希和链接。绝大部分访问来自导入标准库及读取 SDK，
    # 匹配同一目录的长短名称，不为每个 import 重走文件系统。
    immutable = roots((sdk, env["STUDIOX_ESP_SHORT_COMPONENT"], policy))
    allowed = roots(path.realpath(value) for value in (project, sdk, home, policy))
    drives = frozenset(path.splitdrive(value)[0] for value in allowed)
    private = tuple(allowed[0] + entry + "\\" for entry in (".git", ".env", ".studiox"))
    paths = {"open", "os.listdir", "os.scandir", "os.chdir", "os.walk", "os.fwalk"}
    network = {"socket.connect", "socket.bind", "socket.sendto", "socket.sendmsg",
               "socket.getaddrinfo", "socket.gethostbyname", "socket.gethostbyaddr",
               "socket.getnameinfo", "urllib.Request", "http.client.connect", "ftplib.connect"}

    def audit(event, args):
        if event in network:
            # Windows asyncio 用标准库 socketpair 唤醒自身。只接受该函数内部
            # 新分配的自连端点，不开放任意回环地址或宿主上已存在的监听服务。
            if event in ("socket.bind", "socket.connect"):
                caller = sys._getframe(1)
                pair = getattr(sys.modules.get("socket"), "socketpair", None)
                if caller.f_code is getattr(pair, "__code__", None):
                    state = caller.f_locals
                    listener = state.get("lsock")
                    if (event == "socket.bind" and args[0] is listener and args[1] == ("127.0.0.1", 0)):
                        return
                    if (event == "socket.connect" and args[0] is state.get("csock") and
                            args[1][0] == "127.0.0.1" and args[1] == listener.getsockname()):
                        return
            raise PermissionError("STUDIOX_ESP_OFFLINE: " + event)
        if event not in paths or not args or isinstance(args[0], int):
            return
        name = os.fsdecode(args[0]) if args[0] is not None else "."
        if name.lower() == "nul":
            return
        # 在访问任何 UNC 文件服务器或设备路径之前拒绝。
        local = name.replace("/", "\\")
        if not local.startswith("\\\\") and ":" not in local[2:]:
            absolute = normalize(local)
            if (absolute + "\\").startswith(immutable):
                return
            if path.splitdrive(absolute)[0] in drives:
                resolved = normalize(path.realpath(absolute)) + "\\"
                if resolved.startswith(allowed) and not resolved.startswith(private):
                    return
        raise PermissionError("STUDIOX_ESP_INPUT: " + name)

    sys.addaudithook(audit)


try:
    _install()
except BaseException:
    # site.py 对普通导入错误仅打印诊断后继续。策略初始化异常时必须停止。
    raise SystemExit("STUDIOX_ESP_OFFLINE: policy initialization failed")
_studiox_offline = True
