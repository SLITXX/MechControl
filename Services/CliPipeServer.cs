using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MechControl.Services;

/// <summary>
/// 运行中实例的命令管道。客户端连接 \\.\pipe\MechControl，发送一行命令或
/// 一行 JSON 请求，服务器执行后返回一行 JSON，然后关闭连接。
///
/// 协议：
///   请求（纯文本）  --status
///   请求（JSON）    {"args":["--status"]}
///   响应            {"ok":true,"exitCode":0,"command":"status",...}
///
/// 服务器使用独立后台线程，关闭窗口/退出进程时由 Dispose 取消并释放。
/// </summary>
public sealed class CliPipeServer : IDisposable
{
    public const string PipeName = "MechControl";

    private const int MaxInstances = 4;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly EcService _ec;
    private readonly Func<SensorSnapshot?>? _sensorProvider;
    private readonly object _gate = new();

    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <param name="sensorProvider">
    /// 可选：复用主窗口已有的 SensorService。为空时 --status 会临时创建一套。
    /// </param>
    public CliPipeServer(EcService ec, Func<SensorSnapshot?>? sensorProvider = null)
    {
        _ec = ec ?? throw new ArgumentNullException(nameof(ec));
        _sensorProvider = sensorProvider;
    }

    /// <summary>启动后台监听线程；重复调用是安全的。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CliPipeServer));
            }

            if (_thread is { IsAlive: true })
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _cts = cts;
            _thread = new Thread(() =>
            {
                try
                {
                    RunAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    // 正常退出。
                }
                catch (Exception ex)
                {
                    LogError(ex);
                }
            })
            {
                IsBackground = true,
                Name = "MechControl.CliPipeServer",
            };
            _thread.Start();
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;

            try
            {
                pipe = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    MaxInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);

                using var reader = new StreamReader(
                    pipe,
                    Utf8NoBom,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 4096,
                    leaveOpen: true);
                using var writer = new StreamWriter(
                    pipe,
                    Utf8NoBom,
                    bufferSize: 4096,
                    leaveOpen: true)
                {
                    AutoFlush = true,
                    NewLine = "\n",
                };

                string? line = await reader.ReadLineAsync()
                    .WaitAsync(TimeSpan.FromSeconds(10), token)
                    .ConfigureAwait(false);

                string response = string.IsNullOrWhiteSpace(line)
                    ? CliCommandService.BuildErrorJson("请求为空")
                    : HandleLine(line);

                await writer.WriteLineAsync(response).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (TimeoutException)
            {
                // 客户端连上后不发送请求，直接断开，避免占住服务器。
            }
            catch (IOException)
            {
                // 客户端提前断开属于正常情况。
            }
            catch (Exception ex)
            {
                LogError(ex);
                try
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                pipe?.Dispose();
            }
        }
    }

    private string HandleLine(string line)
    {
        string trimmed = line.Trim().TrimStart((char)0xFEFF);
        string[] args;

        if (trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            if (!TryReadJsonArgs(trimmed, out args, out string error))
            {
                return CliCommandService.BuildErrorJson(error);
            }
        }
        else
        {
            args = CliCommandService.SplitCommandLine(trimmed);
        }

        try
        {
            return CliCommandService.Execute(args, _ec, _sensorProvider).Json;
        }
        catch (Exception ex)
        {
            return CliCommandService.BuildErrorJson(
                $"命令执行失败：{ex.Message}",
                CliCommandService.ExitWriteFailed,
                "pipe");
        }
    }

    private static bool TryReadJsonArgs(
        string json, out string[] args, out string error)
    {
        args = Array.Empty<string>();
        error = string.Empty;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("args", out JsonElement element) ||
                element.ValueKind != JsonValueKind.Array)
            {
                error = "请求 JSON 必须是 {\"args\":[...]} 格式";
                return false;
            }

            var list = new List<string>();
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "args 数组只能包含字符串";
                    return false;
                }

                list.Add(item.GetString() ?? string.Empty);
            }

            args = list.ToArray();
            return true;
        }
        catch (JsonException ex)
        {
            error = $"请求 JSON 无效：{ex.Message}";
            return false;
        }
    }

    private static void LogError(Exception ex)
    {
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root))
            {
                root = AppContext.BaseDirectory;
            }

            string directory = Path.Combine(root, "MechControl");
            Directory.CreateDirectory(directory);

            string entry =
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 管道服务器错误：{ex}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(directory, "cli.log"), entry, Utf8NoBom);
        }
        catch
        {
            // 日志失败不影响管道线程。
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Thread? thread;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = _cts;
            thread = _thread;
            _cts = null;
            _thread = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
        }

        if (thread is not null && thread != Thread.CurrentThread)
        {
            try
            {
                thread.Join(2000);
            }
            catch
            {
            }
        }

        cts?.Dispose();
    }
}
