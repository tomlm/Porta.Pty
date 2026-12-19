// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

namespace Porta.Pty.Tests
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using static Porta.Pty.Linux.NativeMethods;

    [TestClass]
    [DoNotParallelize]
    public class BeforeLinuxExecTests
    {
        private const int TimeoutMs = 10000;
        private readonly DirectoryInfo cwd = Directory.CreateTempSubdirectory();
        private string Marker => Path.Combine(this.cwd.FullName, "ran");

        [TestCleanup]
        public void Cleanup() => this.cwd.Delete(recursive: true);

        [TestMethod]
        public async Task MulticastIsRejectedBeforeForkOrCallback()
        {
            int calls = 0;
            var options = this.Shell((_, _) =>
            {
                calls++;
                return Task.FromException(new Exception("lost placement failure"));
            });
            options.BeforeLinuxExecAsync += (_, _) => Task.CompletedTask;

            // Exercise Linux validation even on a machine without the Linux native shim.
            var trace = new System.Diagnostics.TraceSource("gate");
            var error = await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            {
                using var unexpected = await new Linux.PtyProvider().StartTerminalAsync(options, trace, CancellationToken.None);
            });
            error.ParamName.Should().Be(nameof(PtyOptions.BeforeLinuxExecAsync));
            calls.Should().Be(0);
            File.Exists(this.Marker).Should().BeFalse();
        }

        [TestMethod]
        public void CancellationBeforeDecisionDeniesAndPreventsSend()
        {
            using var cts = new CancellationTokenSource();
            bool denied = false;
            var decision = new Linux.PtyProvider.ExecDecision(cts.Token, () => denied = true);
            using var registration = decision.RegisterCancellation();
            cts.Cancel();
            denied.Should().BeTrue();
            Assert.ThrowsExactly<OperationCanceledException>(() => decision.Release(() => Assert.Fail("sent after cancellation")));
        }

        [TestMethod]
        public async Task CancellationCannotFinishDuringPermissionWrite()
        {
            using var cts = new CancellationTokenSource();
            bool denied = false;
            var decision = new Linux.PtyProvider.ExecDecision(cts.Token, () => denied = true);
            using var registration = decision.RegisterCancellation();
            using var sending = new ManualResetEventSlim();
            var cancel = Task.Run(() =>
            {
                sending.Wait(TimeoutMs).Should().BeTrue();
                cts.Cancel();
            });

            decision.Release(() =>
            {
                sending.Set();
                SpinWait.SpinUntil(() => cts.IsCancellationRequested, TimeoutMs).Should().BeTrue();
                cancel.IsCompleted.Should().BeFalse();
            });
            await cancel.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs));
            denied.Should().BeFalse();
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task SpawnPreservesSearchShellFallbackArgumentsEnvironmentAndExit(bool gated, bool asyncIo)
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Unix exec semantics");
                return;
            }

            if (gated) RequireLinux();
            if (asyncIo && !Unix.PtyReaper.Instance.IsSupported) Assert.Inconclusive("Async I/O needs pidfd support");

            // No shebang: search the child's PATH relative to its cwd, then take the ENOEXEC fallback.
            string file = Path.Combine(this.cwd.FullName, "probe");
            // macOS sh supplies its own unexported TERM=dumb. Check the exported variable.
            File.WriteAllText(file,
                "printf '%s\\n' \"$$\" \"$@\" \"$VALUE\" \"${EMPTY-missing}\" >> ran\n"
                + "/usr/bin/printenv TERM >/dev/null\n[ $? -eq 1 ] || exit 38\nexit 37\n");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var options = new PtyOptions
            {
                App = "probe",
                UseAsyncIo = asyncIo,
                CommandLine = new[] { "a b", "", "$literal" },
                Cwd = this.cwd.FullName,
                Rows = 24,
                Cols = 80,
                InheritEnvironment = false,
                Environment = { ["PATH"] = "missing:.", ["VALUE"] = "a=b", ["EMPTY"] = "" },
            };

            using var cts = new CancellationTokenSource(TimeoutMs);
            CancellationToken expectedToken = cts.Token;
            int calls = 0;
            int child = 0;
            if (gated)
            {
                options.BeforeLinuxExecAsync = async (pid, token) =>
                {
                    calls++;
                    child = pid;
                    token.Should().Be(expectedToken);
                    await WaitForGateAsync(pid, token);
                    File.Exists(this.Marker).Should().BeFalse();
                };
            }

            using var connection = await SpawnWithDeadlineAsync(options, cts.Token);
            connection.WaitForExit(TimeoutMs).Should().BeTrue();
            connection.ExitCode.Should().Be(37);
            calls.Should().Be(gated ? 1 : 0);
            if (gated) child.Should().Be(connection.Pid);
            File.ReadAllLines(this.Marker).Should().Equal(connection.Pid.ToString(), "a b", "", "$literal", "a=b", "");
        }

        [TestMethod]
        public async Task UnsupportedPlatformRefusesBeforeLaunch()
        {
            if (OperatingSystem.IsLinux()) Assert.Inconclusive("Linux supports the gate");
            var options = this.Shell((_, _) => throw new Exception("Unexpected callback"));
            await Assert.ThrowsExactlyAsync<PlatformNotSupportedException>(async () =>
            {
                using var unexpected = await SpawnWithDeadlineAsync(options, CancellationToken.None);
            });
            File.Exists(this.Marker).Should().BeFalse();
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RejectionPropagatesAndClosesGateAndController(bool asynchronous)
        {
            RequireLinux();
            using var cts = new CancellationTokenSource(TimeoutMs);
            var rejection = new InvalidOperationException("denied");
            var before = ParentDescriptors();
            int child = 0;
            var options = this.Shell((pid, _) =>
            {
                child = pid;
                if (!asynchronous) throw rejection;
                return Task.FromException(rejection);
            });

            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => SpawnWithDeadlineAsync(options, cts.Token));
            error.Should().BeSameAs(rejection);
            this.AssertDenied(child);
            ParentDescriptors().Except(before).Should().BeEmpty();
        }

        [TestMethod]
        public async Task CancellationDeniesButDoesNotReapUntilDelayedCallbackReturns()
        {
            RequireLinux();
            using var deadline = new CancellationTokenSource(TimeoutMs);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var options = this.Shell(async (pid, token) =>
            {
                token.Should().Be(cancel.Token);
                entered.SetResult(pid);
                // Simulate asynchronous cleanup that completes successfully despite cancellation.
                await finish.Task.WaitAsync(deadline.Token);
            });

            var spawn = SpawnWithDeadlineAsync(options, cancel.Token);
            int child = await entered.Task.WaitAsync(deadline.Token);
            try
            {
                cancel.Cancel();
                await WaitForStateAsync(child, 'Z', deadline.Token);
                spawn.IsCompleted.Should().BeFalse();
            }
            finally
            {
                finish.TrySetResult();
            }

            await Assert.ThrowsAsync<OperationCanceledException>(() => spawn);
            this.AssertDenied(child);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task DeadPeerFailsReadinessAndIsReaped(bool asyncIo)
        {
            RequireLinux();
            if (asyncIo && !Unix.PtyReaper.Instance.IsSupported)
            {
                Assert.Inconclusive("Async I/O needs pidfd support");
            }

            using var cts = new CancellationTokenSource(TimeoutMs);
            int child = 0;
            var options = this.Shell(async (pid, token) =>
            {
                child = pid;
                pid.Should().BePositive();
                pty_kill(pid, SIGKILL).Should().Be(0);
                await WaitForStateAsync(pid, 'Z', token);
            });
            options.UseAsyncIo = asyncIo;
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => SpawnWithDeadlineAsync(options, cts.Token));
            error.Message.Should().StartWith($"Could not prepare PTY child {child}:");
            this.AssertDenied(child);
        }

        [TestMethod]
        public async Task StoppedChildCannotHoldReadinessOpen()
        {
            RequireLinux();
            using var cts = new CancellationTokenSource(TimeoutMs);
            // Keep ownership here even if the readiness deadline regresses. No watcher or
            // provider cleanup can have collected this PID before the finally block.
            var result = this.SpawnNative(out int gate);
            result.Pid.Should().BePositive();
            try
            {
                await WaitForGateAsync(result.Pid, cts.Token);
                const int SIGSTOP = 19;
                pty_kill(result.Pid, SIGSTOP).Should().Be(0);
                await WaitForStateAsync(result.Pid, 'T', cts.Token);
                var readiness = Task.Run(() => Linux.PtyProvider.WaitForReadinessAsync(result.Pid, gate, cts.Token));
                var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => readiness.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs)));
                error.Message.Should().Be($"Could not prepare PTY child {result.Pid}: no readiness reply.");
            }
            finally
            {
                cts.Cancel();
                this.AbortOwnedChild(result, gate);
            }

            this.AssertDenied(result.Pid);
        }

        [TestMethod]
        public async Task SpawningWorkerExitWakesStoppedGateWithoutAuthorizingExec()
        {
            RequireLinux();
            using var cts = new CancellationTokenSource(TimeoutMs);
            using var finishWorker = new ManualResetEventSlim();
            var spawned = new TaskCompletionSource<(PtySpawnResult Result, int Gate)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try
                {
                    var child = this.SpawnNative(out int gate);
                    spawned.SetResult((child, gate));
                    finishWorker.Wait(TimeoutMs);
                }
                catch (Exception error)
                {
                    spawned.TrySetException(error);
                }
            }) { IsBackground = true };
            worker.Start();
            var (result, gate) = await spawned.Task.WaitAsync(cts.Token);
            result.Pid.Should().BePositive();
            try
            {
                await WaitForGateAsync(result.Pid, cts.Token);
                const int SIGSTOP = 19;
                pty_kill(result.Pid, SIGSTOP).Should().Be(0);
                await WaitForStateAsync(result.Pid, 'T', cts.Token);
                finishWorker.Set();
                worker.Join(TimeoutMs).Should().BeTrue();

                // The worker's exit should only wake the child. A reply proves it is alive,
                // and sleeping on the second read proves it still needs the final byte.
                await Linux.PtyProvider.WaitForReadinessAsync(result.Pid, gate, cts.Token)
                    .WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs));
                await WaitForStateAsync(result.Pid, 'S', cts.Token);
                File.Exists(this.Marker).Should().BeFalse();
            }
            finally
            {
                finishWorker.Set();
                this.AbortOwnedChild(result, gate);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task GatedWatchFailureOrCancellationNeverExecutes(bool cancelAfterWatch)
        {
            RequireLinux();
            var reaper = Unix.PtyReaper.Instance;
            if (!reaper.IsSupported) Assert.Inconclusive("Async I/O needs pidfd support");
            var watch = reaper.WatchGatedChild;
            using var cts = new CancellationTokenSource(TimeoutMs);
            int child = 0;
            bool reachedWatch = false;
            var options = this.Shell((pid, _) =>
            {
                child = pid;
                return Task.CompletedTask;
            });
            options.UseAsyncIo = true;
            reaper.WatchGatedChild = (queue, pid) =>
            {
                if (pid != child) return watch(queue, pid);
                reachedWatch = true;
                if (!cancelAfterWatch)
                {
                    Marshal.SetLastPInvokeError(24); // EMFILE
                    return -1;
                }

                int rc = watch(queue, pid);
                cts.Cancel();
                return rc;
            };
            try
            {
                if (cancelAfterWatch)
                {
                    await Assert.ThrowsAsync<OperationCanceledException>(() => SpawnWithDeadlineAsync(options, cts.Token));
                }
                else
                {
                    var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                        () => SpawnWithDeadlineAsync(options, cts.Token));
                    error.Message.Should().Contain($"Could not watch gated pty child {child} for exit (errno 24)");
                }

                reachedWatch.Should().BeTrue();
                this.AssertDenied(child);
            }
            finally
            {
                reaper.WatchGatedChild = watch;
            }
        }

        [TestMethod]
        public async Task OldCollectorCannotRemoveReplacementRegistration()
        {
            if (OperatingSystem.IsWindows()) Assert.Inconclusive("Unix reaper");
            var reaper = Unix.PtyReaper.Instance;
            if (!reaper.IsSupported) Assert.Inconclusive("Requires the Unix reaper");
            const int syntheticPid = int.MaxValue;
            var watch = reaper.WatchGatedChild;
            var replacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reaper.WatchGatedChild = (queue, pid) => pid == syntheticPid ? 0 : watch(queue, pid);
            try
            {
                // The sweep's first attempt models waitpid returning while another spawn
                // registers the recycled number. The next sweep must find that new entry.
                reaper.RegisterGated(syntheticPid, (int pid, ref int status) =>
                {
                    reaper.RegisterGated(pid, (int next, ref int _) => next,
                        _ => replacement.TrySetResult(), () => { });
                    return pid;
                }, _ => { }, () => { });
                await replacement.Task.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs));
            }
            finally
            {
                reaper.WatchGatedChild = watch;
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int dup(int fd);

        [DllImport("libc", SetLastError = true)]
        private static extern int socketpair(int domain, int type, int protocol, [Out] int[] pair);

        [DllImport("libc", SetLastError = true)]
        private static extern int open(string path, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern nint recv(int fd, out byte value, nuint count, int flags);

        [TestMethod]
        public async Task ManagedSpawnRejectsDeadChildEvenWhenPeerCopyAcceptsProbe()
        {
            RequireLinux();
            using var cts = new CancellationTokenSource(TimeoutMs);
            var pair = new int[2];
            socketpair(1, 1 | 0x80000, 0, pair).Should().Be(0); // AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC
            int copy = dup(pair[1]);
            pty_close(pair[1]);
            int gate = -1;
            try
            {
                copy.Should().BeGreaterThanOrEqualTo(0);
                // Substitute the socketpair for the real gate to model a foreign fork retaining
                // the peer. The PID, controller, release decision and cleanup are all real.
                var result = this.SpawnNative(out gate);
                result.Pid.Should().BePositive();
                int writer = pair[0];
                pair[0] = -1; // ownership passes to CompleteGatedSpawnAsync
                var spawn = Task.Run(() => Linux.PtyProvider.CompleteGatedSpawnAsync(
                    result, writer, false, async (pid, token) =>
                    {
                        pty_deny_exec(gate).Should().Be(0);
                        await WaitForStateAsync(pid, 'Z', token);
                    }, cts.Token));
                var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                {
                    using var unexpected = await spawn.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs));
                });
                error.Message.Should().Be($"Could not prepare PTY child {result.Pid}: no readiness reply.");
                const int MSG_DONTWAIT = 0x40;
                ((long)recv(copy, out byte probe, 1, MSG_DONTWAIT)).Should().Be(1);
                probe.Should().Be((byte)'R');
                ((long)recv(copy, out _, 1, MSG_DONTWAIT)).Should().Be(0, "no permission followed the probe");
                this.AssertDenied(result.Pid);
            }
            finally
            {
                if (gate >= 0) pty_close(gate);
                if (copy >= 0) pty_close(copy);
                if (pair[0] >= 0) pty_close(pair[0]);
            }
        }

        [TestMethod]
        public async Task ConcurrentGatesDropInheritedDescriptorsBeforeWaiting()
        {
            RequireLinux();
            using var cts = new CancellationTokenSource(TimeoutMs);
            var outer = this.Shell(async (first, token) =>
            {
                await WaitForGateAsync(first, token);
                var inner = this.Shell(WaitForGateAsync);
                inner.CommandLine = new[] { "-c", "test ! -e /proc/self/fd/3 && test ! -e /proc/self/fd/4" };
                using var other = await SpawnWithDeadlineAsync(inner, token);
                other.WaitForExit(TimeoutMs).Should().BeTrue();
                other.ExitCode.Should().Be(0);
                File.Exists(this.Marker).Should().BeFalse();
            });

            int directory = open(this.cwd.FullName, 0x80000); // O_RDONLY | O_CLOEXEC
            directory.Should().BeGreaterThanOrEqualTo(0);
            try
            {
                using var connection = await SpawnWithDeadlineAsync(outer, cts.Token);
                connection.WaitForExit(TimeoutMs).Should().BeTrue();
                File.ReadAllText(this.Marker).Should().Be("yes");
            }
            finally
            {
                pty_close(directory);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ClosingNativeGateWithoutPermissionDeniesExec(bool holdWriterCopy)
        {
            RequireLinux();
            var result = this.SpawnNative(out int gate);
            result.Pid.Should().BePositive();
            int status = 0;
            bool collected = false;
            int copy = -1;
            try
            {
                if (holdWriterCopy)
                {
                    copy = dup(gate);
                    copy.Should().BeGreaterThanOrEqualTo(0);
                    pty_deny_exec(gate).Should().Be(0);
                }

                int closed = pty_close(gate);
                gate = -1;
                closed.Should().Be(0);
                collected = SpinWait.SpinUntil(() => pty_waitpid(result.Pid, ref status, WNOHANG) == result.Pid, TimeoutMs);
                collected.Should().BeTrue();
                const int ECANCELED = 125; // Linux x64 and arm64
                status.Should().Be(ECANCELED << 8, "the child must reach the gate and reject EOF");
                File.Exists(this.Marker).Should().BeFalse();
            }
            finally
            {
                if (gate >= 0) pty_close(gate);
                if (copy >= 0) pty_close(copy);
                if (!collected)
                {
                    pty_kill(result.Pid, SIGKILL);
                    pty_waitpid(result.Pid, ref status, 0);
                }

                pty_close(result.MasterFd);
            }
        }

        private PtySpawnResult SpawnNative(out int gate)
        {
            var term = new PtyTermios { CC = new byte[32] };
            var size = new PtyWinSize(24, 80);
            return pty_spawn_gated_ready("/bin/sh", new string?[] { "sh", "-c", "echo yes > ran", null },
                null, this.cwd.FullName, ref term, ref size, PTY_SPAWN_CLEAR_ENV, out gate);
        }

        private void AbortOwnedChild(PtySpawnResult result, int gate)
        {
            pty_deny_exec(gate);
            pty_close(gate);
            pty_kill(result.Pid, SIGKILL);
            pty_close(result.MasterFd);
            int status = 0;
            SpinWait.SpinUntil(() => pty_waitpid(result.Pid, ref status, WNOHANG) == result.Pid, TimeoutMs)
                .Should().BeTrue("the test must collect its own child");
        }

        // The spawn token stops applying at permission. Bound even a synchronous stall
        // in startup or cleanup independently of whether the provider observes that token.
        private static Task<IPtyConnection> SpawnWithDeadlineAsync(PtyOptions options, CancellationToken token) =>
            Task.Run(() => PtyProvider.SpawnAsync(options, token)).WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs));

        private PtyOptions Shell(Func<int, CancellationToken, Task> callback) => new()
        {
            App = "/bin/sh",
            CommandLine = new[] { "-c", "printf yes > ran" },
            Cwd = this.cwd.FullName,
            Rows = 24,
            Cols = 80,
            BeforeLinuxExecAsync = callback,
        };

        private static void RequireLinux()
        {
            if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux-only PTY gate");
        }

        private static async Task WaitForGateAsync(int pid, CancellationToken token)
        {
            string dir = $"/proc/{pid}/fd";
            while (true)
            {
                int count = Directory.GetFileSystemEntries(dir).Length;
                if ((count == 4 || (count == 5 && new FileInfo($"{dir}/4").LinkTarget == "anon_inode:[pidfd]")) &&
                    new FileInfo($"{dir}/3").LinkTarget?.StartsWith("socket:") == true)
                {
                    return;
                }

                await Task.Delay(5, token);
            }
        }

        private static async Task WaitForStateAsync(int pid, char state, CancellationToken token)
        {
            while (!File.ReadLines($"/proc/{pid}/status").Any(line => line.StartsWith($"State:\t{state}")))
            {
                await Task.Delay(5, token);
            }
        }

        private static string[] ParentDescriptors() => Directory.GetFileSystemEntries("/proc/self/fd")
            .Select(path => new FileInfo(path))
            .Where(fd => fd.LinkTarget is string target && (target.StartsWith("socket:") || target.EndsWith("/ptmx")))
            .Select(fd => $"{fd.Name} {fd.LinkTarget}")
            .ToArray();

        private void AssertDenied(int child)
        {
            child.Should().BePositive();
            int status = 0;
            int result = pty_waitpid(child, ref status, WNOHANG);
            int error = Marshal.GetLastPInvokeError();
            result.Should().Be(-1);
            error.Should().Be(10, "ECHILD means the child was already collected");
            File.Exists(this.Marker).Should().BeFalse();
        }
    }
}
