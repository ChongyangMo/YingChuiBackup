using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntoCopy
{
    internal static class ScreenOffPowerRequests
    {
        public static void Capture(int sequence, long startedAt, string stage) =>
            _ = Task.Run(() => CaptureAsync(sequence, startedAt, stage));

        private static async Task CaptureAsync(int sequence, long startedAt, string stage)
        {
            long sampledAt = Environment.TickCount64;
            string result;
            try
            {
                result = await ReadRequestsAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = "读取超时";
            }
            catch (Exception ex)
            {
                result = $"读取失败（错误码 0x{ex.HResult:X8}）";
            }

            AppLogger.Log($"息屏诊断 #{sequence} +{sampledAt - startedAt} 毫秒：{stage}的电源请求快照，" +
                $"采样耗时 {Environment.TickCount64 - sampledAt} 毫秒。{result}。");
        }

        private static async Task<string> ReadRequestsAsync()
        {
            Encoding encoding = CodePagesEncodingProvider.Instance.GetEncoding((int)NativeMethods.GetOEMCP()) ?? Encoding.UTF8;
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                    Arguments = "/requests",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = encoding,
                    StandardErrorEncoding = encoding
                }
            };
            if (!process.Start())
                return "无法启动电源请求查询";

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    try { process.Kill(); }
                    catch (InvalidOperationException) { /* 查询进程已自行退出。 */ }
                }

                throw;
            }

            string stdout = await output.ConfigureAwait(false);
            string stderr = await error.ConfigureAwait(false);
            string oneLine = string.Join(" | ", (stdout + "\n" + stderr)
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            if (oneLine.Length > 1200)
                oneLine = oneLine[..1200] + "（后续内容省略）";
            return process.ExitCode == 0
                ? (oneLine.Length == 0 ? "查询未返回内容" : oneLine)
                : $"查询失败（退出码 {process.ExitCode}）{(oneLine.Length == 0 ? "" : $"，{oneLine}")}";
        }
    }
}
