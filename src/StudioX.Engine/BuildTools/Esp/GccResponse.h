#pragma once

#include "GccPlan.h"

namespace studiox::gcc_response {

// 与 libiberty 的 expandargv 成对。按编译器代码页的字节转义，避免双字节字符
// 中的 0x5c 被当成反斜杠。空参数、空格和引号必须按原值传入每个阶段。
inline std::string encode(const Command& command) {
    std::string bytes;
    for (size_t i = 1; i < command.size(); ++i) {
        const auto& arg = command[i];
        if ((!arg.empty() && arg.front() == L'@') || arg.find_first_of(L"\0\x1a\r\n", 0, 4) != arg.npos)
            throw std::runtime_error("Unsafe GCC response argument");
        bytes += '"';
        if (!arg.empty()) {
            const auto count = static_cast<int>(arg.size());
            const auto length = WideCharToMultiByte(CP_ACP, 0, arg.data(), count, nullptr, 0, nullptr, nullptr);
            if (length <= 0) throw std::runtime_error("Cannot encode GCC response argument");
            std::string word(static_cast<size_t>(length), '\0');
            if (WideCharToMultiByte(CP_ACP, 0, arg.data(), count, word.data(), length, nullptr, nullptr) != length ||
                gcc_plan::wide(word) != arg)
                throw std::runtime_error("Lossy GCC response argument");
            for (char c : word) {
                if (c == '\\' || c == '"') bytes += '\\';
                bytes += c;
            }
        }
        bytes += "\"\n";
        if (bytes.size() > 16 * 1024 * 1024) throw std::runtime_error("GCC response is too large");
    }
    return bytes;
}

// 仅在模拟受限令牌时调用。使用已核实的本机卷和一次性文件名，不跟随重解析点，
// 不继承句柄。创建时即禁止写共享和删除共享，子进程退出前不能替换参数文件。
inline gcc_plan::InputHandle create(const Command& command, std::wstring& path) {
    if (!gcc_plan::drivePath(path) || path.find(L'/') != path.npos ||
        path.find(L"\\..\\") != path.npos || path.find(L"\\.\\") != path.npos)
        throw std::runtime_error("Invalid private GCC temporary directory");
    const auto& volume = gcc_plan::localVolumes[path[0] >= L'a' ? path[0] - L'a' : path[0] - L'A'];
    if (volume.empty()) throw std::runtime_error("Nonlocal GCC temporary directory");
    const auto bytes = encode(command);
    if (path.back() != L'\\') path += L'\\';
    // 私有目录由宿主随机创建，进程号和计数器区分同一构建的并发命令。
    // 防覆盖依靠内核 FILE_CREATE；即使名称碰撞也只报错，不打开已有文件。
    LARGE_INTEGER counter;
    if (!QueryPerformanceCounter(&counter)) throw std::runtime_error("Cannot name private GCC response");
    path += L"sx-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(counter.QuadPart) + L".rsp";
    std::wstring native = volume + path.substr(2);
    if (native.size() >= 32767) throw std::runtime_error("Private GCC response path too long");

    auto proc = GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtCreateFile");
    if (!proc) throw std::runtime_error("NtCreateFile unavailable");
    decltype(&NtCreateFile) createFile;
    std::memcpy(&createFile, &proc, sizeof(createFile));
    const auto size = static_cast<USHORT>(native.size() * sizeof(wchar_t));
    UNICODE_STRING name{size, size, native.data()};
    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE, nullptr, nullptr);
    HANDLE raw = nullptr;
    IO_STATUS_BLOCK status{};
    auto result = createFile(&raw, FILE_WRITE_DATA | SYNCHRONIZE, &attrs, &status, nullptr,
        FILE_ATTRIBUTE_TEMPORARY, FILE_SHARE_READ, FILE_CREATE,
        FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT, nullptr, 0);
    if (result != 0) throw std::runtime_error("Cannot create private GCC response");
    gcc_plan::InputHandle file(raw, CloseHandle);
    DWORD written = 0;
    if (!WriteFile(raw, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) || written != bytes.size())
        throw std::runtime_error("Cannot write private GCC response");
    return file;
}

} // namespace studiox::gcc_response
