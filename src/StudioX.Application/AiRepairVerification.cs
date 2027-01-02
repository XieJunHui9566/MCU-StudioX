namespace StudioX.Application;

using System.Text.Json;
using StudioX.Application.Mcp;

/// <summary>按整批工具回执决定复验。验证范围只来自本轮主动请求，日志、文件和模型文本均不能指定重试命令。</summary>
internal sealed class AiRepairVerification
{
    private bool? retrySimulation;
    private int remaining = 2;
    private string? lastFailure;
    private int? lastWrite;

    internal void Stop()
    {
        retrySimulation = null;
        lastWrite = null;
    }

    private static bool IsRepair(string name) => name is
        "editor_apply_plan" or "project_patch_file" or "project_edit_file" or "project_create_file" or
        "ag32_interconnect_apply" or "ag32_pin_plan_apply" or "ag32_logic_workflow_settings" or "graphical_sources_apply";

    // 返回值非空时同批后续工具必须留到模型取得失败结果并重新决策后，避免批准一半仍继续执行。
    internal string? Observe(string name, string arguments, StudioXMcpToolResult response, int receiptIndex)
    {
        if (response.FailureCode is { } error)
        {
            Stop();
            return IsRepair(name) || error is "MCP_APPROVAL_DENIED" or "MCP_PROJECT_CHANGED" or "MCP_UNSAVED_FILES" or "CHECKPOINT_CONFLICT"
                ? error : null;
        }
        if (name is "project_build" or "ag32_ip_verify" or "ag32_logic_simulate" or "project_checkpoint_restore")
        {
            Stop();
            return null;
        }
        if (name == "project_verify")
        {
            ObserveVerification(arguments, response.Text);
            return null;
        }
        if (!IsRepair(name))
        {
            return null;
        }
        try
        {
            using var json = JsonDocument.Parse(response.Text);
            var receipt = json.RootElement;
            if (receipt.TryGetProperty("unchanged", out var unchanged) && unchanged.ValueKind == JsonValueKind.True)

            {
                return null;
            }
            if (name == "ag32_logic_workflow_settings" && receipt.TryGetProperty("changed", out var changed) &&
                changed.ValueKind == JsonValueKind.False)
            {
                return null;
            }
            var key = name switch
            {
                "editor_apply_plan" => "status",
                "project_create_file" => "created",
                "ag32_logic_workflow_settings" => "changed",
                "ag32_interconnect_apply" or "ag32_pin_plan_apply" => "applied",
                _ => "saved"
            };
            if (receipt.TryGetProperty(key, out var value) &&
                (key == "status" ? value.ValueKind == JsonValueKind.String && value.GetString() == "applied"
                    : value.ValueKind == JsonValueKind.True))
            {
                if (retrySimulation.HasValue)
                {
                    lastWrite = receiptIndex;
                }
                return null;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // 非标准写入回执也不能用来验证一个可能尚未完成的方案。
        }
        Stop();
        return "MCP_WRITE_INCOMPLETE";
    }

    internal void ObserveVerification(string arguments, string response)
    {
        Stop();
        if (remaining == 0)
        {
            return;
        }
        try
        {
            using var json = JsonDocument.Parse(response);
            var result = json.RootElement;
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) ||
                status.GetString() != "failed" || !result.TryGetProperty("Success", out var success) || success.ValueKind != JsonValueKind.False ||
                !result.TryGetProperty("stale", out var stale) || stale.ValueKind != JsonValueKind.False ||
                !result.TryGetProperty("TimedOut", out var timedOut) || timedOut.ValueKind != JsonValueKind.False ||
                !result.TryGetProperty("diagnostics", out var diagnostics) ||
                diagnostics.ValueKind != JsonValueKind.Array || diagnostics.GetArrayLength() == 0)
            {
                return;
            }
            var failure = diagnostics[0].GetRawText();
            if (failure == lastFailure)
            {
                return;
            }
            using var request = JsonDocument.Parse(arguments);
            var hasScope = request.RootElement.TryGetProperty("simulate", out var simulate);
            if (hasScope && simulate.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return;
            }
            lastFailure = failure;
            retrySimulation = hasScope && simulate.GetBoolean();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // 不完整的回执、权限拒绝和非标准参数都不能触发自动执行。
        }
    }

    internal (int ReceiptIndex, AiToolCall Call)? EndBatch()
    {
        if (lastWrite is not { } index || remaining <= 0 || retrySimulation is not { } simulate)
        {
            return null;
        }
        remaining--;
        Stop();
        return (index, new("verify_" + Guid.NewGuid().ToString("N"), "project_verify", simulate ? """{"simulate":true}""" : "{}"));
    }
}
