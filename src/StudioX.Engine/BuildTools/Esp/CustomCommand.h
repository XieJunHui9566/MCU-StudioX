// 低完整性侧只递交参数。自定义程序及其子进程始终由容器内的固定入口启动。
namespace {
void transfer(HANDLE pipe, void* memory, DWORD bytes, bool sending) {
    auto p = static_cast<BYTE*>(memory);
    while (bytes) {
        DWORD done = 0;
        check(sending ? WriteFile(pipe, p, bytes, &done, nullptr) :
            ReadFile(pipe, p, bytes, &done, nullptr), "custom command transport");
        require(done > 0, "incomplete custom command");
        bytes -= done;
        p += done;
    }
}

int custom(int argc, wchar_t** argv) {
    wstring id = env(L"STUDIOX_CUSTOM_PIPE");
    require(id.size() == 32 && id.find_first_not_of(L"0123456789abcdef") == id.npos, "invalid command channel");
    wstring name = L"\\\\.\\pipe\\StudioX-Esp-" + id;
    vector<wchar_t> cwd(32768);
    DWORD length = GetCurrentDirectoryW(static_cast<DWORD>(cwd.size()), cwd.data());
    require(length && length < cwd.size(), "invalid working directory");
    wstring request(cwd.data(), length + 1);
    for (int i = 2; i < argc; ++i) {
        request += argv[i];
        request += L'\0';
    }
    require(request.size() <= 65536, "custom command too long");
    Handle channel;
    while (true) {
        channel.value = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
            SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        if (channel.value != INVALID_HANDLE_VALUE) break;
        check(GetLastError() == ERROR_PIPE_BUSY && WaitNamedPipeW(name.c_str(), 120000), "custom command channel");
    }
    DWORD count = static_cast<DWORD>(request.size() * sizeof(wchar_t));
    transfer(channel.value, &count, sizeof(count), true);
    transfer(channel.value, request.data(), count, true);
    DWORD header[3];
    transfer(channel.value, header, sizeof(header), false);
    for (int i : {1, 2}) {
        require(header[i] <= 8 * 1024 * 1024, "invalid diagnostic length");
        vector<BYTE> data(header[i]);
        transfer(channel.value, data.data(), header[i], false);
        transfer(GetStdHandle(i == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE), data.data(), header[i], true);
    }
    return static_cast<int>(header[0]);
}

int dispatch(int argc, wchar_t** argv) {
    Handle token;
    check(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value), "custom command token");
    DWORD container = 0, size = 0;
    check(GetTokenInformation(token.value, TokenIsAppContainer, &container, sizeof(container), &size), "verify container");
    require(container == 1 && argc >= 4 && *argv[3], "custom command requires an AppContainer");
    // 服务端不会解析工程给出的路径。工作目录、程序搜索及文件访问全都发生在内核隔离生效之后。
    check(SetCurrentDirectoryW(argv[2]), "custom working directory");
    wstring line;
    for (int i = 3; i < argc; ++i) {
        if (i != 3) line += L' ';
        line += quote(argv[i]);
    }
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    PROCESS_INFORMATION pi{};
    check(CreateProcessW(nullptr, line.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW,
        nullptr, nullptr, &si, &pi), "start isolated custom command");
    CloseHandle(pi.hThread);
    Handle child;
    child.value = pi.hProcess;
    check(WaitForSingleObject(child.value, INFINITE) == WAIT_OBJECT_0, "wait for custom command");
    DWORD ec;
    check(GetExitCodeProcess(child.value, &ec), "custom exit status");
    return static_cast<int>(ec);
}
} // namespace
