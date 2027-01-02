#pragma once

#include "GccPlan.h"
#include <cstdlib>

namespace studiox {

// ESP-IDF 5.5 的应用和引导程序均明确关闭 LTO。对应的 collect2 只向 ld 转发
// 链接参数并丢弃 -fno-lto。保留第一个路径给调用方核验身份，绝不直接执行计划里的程序。
inline Command parseLinkPlan(const std::string& bytes) {
    auto steps = parsePlan(bytes, gcc_plan::Phase::Link);
    auto& args = steps.front();
    if (args[1] != L"-fno-lto")
        throw std::runtime_error("Protected ESP linking requires -fno-lto; LTO and plugins are unsupported");

    bool output = false, sysroot = false, dynconfig = false;
    for (size_t i = 2; i < args.size(); ++i) {
        std::wstring_view arg(args[i]);
        if (arg.empty() || arg.front() != L'-') continue;
        if (arg == L"-o") {
            if (output || i + 1 == args.size() || args[i + 1].empty() || args[i + 1].front() == L'-')
                throw std::runtime_error("Invalid GCC link output");
            output = true;
            continue;
        }
        if (arg.rfind(L"--sysroot=", 0) == 0) {
            if (sysroot || !gcc_plan::drivePath(arg.substr(10)))
                throw std::runtime_error("Invalid GCC linker sysroot");
            sysroot = true;
            continue;
        }
        if (arg.rfind(L"--dynconfig=", 0) == 0) {
            // 裸 SO 名决定多库，实际配置文件由宿主按目标锁定。不得在这里替换为绝对路径。
            const auto* path = _wgetenv(L"XTENSA_GNU_CONFIG");
            const std::wstring_view config(path ? path : L"");
            if (dynconfig || !gcc_plan::drivePath(config) || arg.size() == 12 ||
                arg.substr(12) != config.substr(config.find_last_of(L"/\\") + 1))
                throw std::runtime_error("Unexpected Xtensa linker configuration");
            dynconfig = true;
            continue;
        }

        // GNU ld 的长选项接受单、双连字符及无歧义缩写。拒绝会加载代码、启动
        // 其他程序或要求 collect2 选择其他链接器的选项，不能删掉选项后继续链接。
        arg.remove_prefix(arg.substr(0, 2) == L"--" ? 2 : 1);
        const auto name = arg.substr(0, arg.find(L'='));
        auto abbreviation = [&](std::wstring_view full) {
            return name.size() >= 2 && full.substr(0, name.size()) == name;
        };
        if (name.empty() || name.rfind(L"pl", 0) == 0 || name.rfind(L"flto", 0) == 0 ||
            name.rfind(L"fno-lto", 0) == 0 || name.rfind(L"fuse-ld", 0) == 0 ||
            name == L"debug" || name == L"help" || name == L"version" ||
            abbreviation(L"error-handling-script") || abbreviation(L"dynconfig") ||
            abbreviation(L"sysroot") || abbreviation(L"output") || args[i].rfind(L"-o", 0) == 0)
            throw std::runtime_error("Unsupported ESP linker option, plugin or extra process");
    }
    if (!output || !sysroot) throw std::runtime_error("Incomplete ESP-IDF link plan");
    args.erase(args.begin() + 1);
    return std::move(args);
}

} // namespace studiox
