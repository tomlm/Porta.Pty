// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Porta.Pty.Linux
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using static Porta.Pty.Linux.NativeMethods;

    /// <summary>
    /// Provides a pty connection for linux machines.
    /// </summary>
    internal class PtyProvider : Unix.PtyProvider
    {
        /// <inheritdoc/>
        public override Task<IPtyConnection> StartTerminalAsync(PtyOptions options, TraceSource trace, CancellationToken cancellationToken)
        {
            var winSize = new PtyWinSize((ushort)options.Rows, (ushort)options.Cols);

            string?[] terminalArgs = GetExecvpArgs(options);

            // Convert environment dictionary to "KEY=VALUE" string array for native code
            // A clean environment always passes an array, empty or not: null would mean "inherit".
            // With InheritEnvironment, SpawnAsync's merge already starts from PlatformServices' default TERM, so a TERM
            // missing here was removed on purpose (an empty value) and must stay removed.
            IEnumerable<KeyValuePair<string, string>> environment = options.Environment ?? new Dictionary<string, string>();

            string?[] envp = environment
                .Select(kvp => $"{kvp.Key}={kvp.Value}")
                .Concat(new string?[] { null }) // NULL-terminated
                .ToArray();

            var controlCharacters = new Dictionary<TermSpecialControlCharacter, sbyte>
            {
                { TermSpecialControlCharacter.VEOF, 4 },
                { TermSpecialControlCharacter.VEOL, -1 },
                { TermSpecialControlCharacter.VEOL2, -1 },
                { TermSpecialControlCharacter.VERASE, 0x7f },
                { TermSpecialControlCharacter.VWERASE, 23 },
                { TermSpecialControlCharacter.VKILL, 21 },
                { TermSpecialControlCharacter.VREPRINT, 18 },
                { TermSpecialControlCharacter.VINTR, 3 },
                { TermSpecialControlCharacter.VQUIT, 0x1c },
                { TermSpecialControlCharacter.VSUSP, 26 },
                { TermSpecialControlCharacter.VSTART, 17 },
                { TermSpecialControlCharacter.VSTOP, 19 },
                { TermSpecialControlCharacter.VLNEXT, 22 },
                { TermSpecialControlCharacter.VDISCARD, 15 },
                { TermSpecialControlCharacter.VMIN, 1 },
                { TermSpecialControlCharacter.VTIME, 0 },
            };

            var term = new PtyTermios(
                inputFlag: TermInputFlag.ICRNL | TermInputFlag.IXON | TermInputFlag.IXANY | TermInputFlag.IMAXBEL | TermInputFlag.BRKINT | TermInputFlag.IUTF8,
                outputFlag: TermOutputFlag.OPOST | TermOutputFlag.ONLCR,
                controlFlag: TermControlFlag.CREAD | TermControlFlag.CS8 | TermControlFlag.HUPCL,
                localFlag: TermLocalFlag.ICANON | TermLocalFlag.ISIG | TermLocalFlag.IEXTEN | TermLocalFlag.ECHO | TermLocalFlag.ECHOE | TermLocalFlag.ECHOK | TermLocalFlag.ECHOKE | TermLocalFlag.ECHOCTL,
                speed: TermSpeed.B38400,
                controlCharacters: controlCharacters);
    
            // Use native shim to spawn process - this avoids W^X issues
            // by performing fork+exec entirely in native code
            // The child gets exactly options.Environment. With InheritEnvironment, PtyProvider.SpawnAsync has already
            // merged the process environment with the given variables and removed those given an empty value, so
            // the shim must not start again from the native environ: a removed variable would come back from it.
            var beforeExec = options.BeforeLinuxExecAsync;
            int gateFd = -1;
            PtySpawnResult result;
            if (beforeExec == null)
            {
                result = pty_spawn_ex(options.App, terminalArgs, envp, options.Cwd, ref term, ref winSize, PTY_SPAWN_CLEAR_ENV);
            }
            else
            {
                if (!beforeExec.HasSingleTarget)
                {
                    throw new ArgumentException("BeforeLinuxExecAsync requires one callback.", nameof(options.BeforeLinuxExecAsync));
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    result = pty_spawn_gated_ready(options.App, terminalArgs, envp, options.Cwd, ref term, ref winSize, PTY_SPAWN_CLEAR_ENV, out gateFd);
                }
                catch (EntryPointNotFoundException ex)
                {
                    throw new PlatformNotSupportedException($"{nameof(PtyOptions.BeforeLinuxExecAsync)} requires a newer Linux PTY shim.", ex);
                }
            }

            if (result.Pid == -1)
            {
                throw new InvalidOperationException(
                    $"pty_spawn failed for '{options.App}': error={result.Error} "
                    + $"({GetErrorMessage(result.Error)}), masterFd={result.MasterFd}, pid={result.Pid}");
            }
            
            if (beforeExec != null)
            {
                return CompleteGatedSpawnAsync(result, gateFd, options.UseAsyncIo, beforeExec, cancellationToken);
            }

            try
            {
                return Task.FromResult<IPtyConnection>(new PtyConnection(result.MasterFd, result.Pid, options.UseAsyncIo));
            }
            catch
            {
                // The child is already running and the controller already open, so a constructor
                // that refuses the connection would otherwise strand both.
                AbortSpawn(result);
                throw;
            }
        }

        internal static async Task<IPtyConnection> CompleteGatedSpawnAsync(
            PtySpawnResult result, int gateFd, bool useAsyncIo,
            Func<int, CancellationToken, Task> beforeExec, CancellationToken cancellationToken)
        {
            PtyConnection? connection = null;
            try
            {
                // Only the connection starts a watcher. Until the callback settles even a dead
                // child must remain ours: racing the callback with WaitAsync could recycle its PID.
                var decision = new ExecDecision(cancellationToken, () => pty_deny_exec(gateFd));
                using (decision.RegisterCancellation())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await beforeExec(result.Pid, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    await WaitForReadinessAsync(result.Pid, gateFd, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();

                    // Fail before permission if the reaper's poller cannot allocate its wakeup
                    // pipe. Blocking connections need neither the poller nor a pidfd.
                    if (useAsyncIo)
                    {
                        _ = Unix.PtyPoller.Instance;
                    }

                    connection = new PtyConnection(result.MasterFd, result.Pid, useAsyncIo, deferWatcher: true);
                    // No user code until both the native child and its watcher are ready.
                    // The watcher may collect only after the final byte has been sent.
                    connection.WatchAndCommit(() => decision.Release(() =>
                    {
                        if (pty_release_exec(gateFd) != 0)
                        {
                            throw new InvalidOperationException($"Could not release PTY child {result.Pid}: {GetErrorMessage(Marshal.GetLastPInvokeError())}");
                        }
                    }));
                }

                return connection;
            }
            catch
            {
                // Shutdown affects inherited copies too. Deny before signalling or collecting.
                pty_deny_exec(gateFd);
                pty_close(gateFd);
                gateFd = -1;
                pty_kill(result.Pid, SIGKILL);
                if (connection == null)
                {
                    pty_close(result.MasterFd);
                }
                else
                {
                    connection.Dispose();
                }

                // Do not hold the spawn open for an uninterruptible child. The sole collector
                // continues until waitpid completes, without ever signalling that PID again.
                Task reap = ReapAbortedChildAsync(result.Pid);
                if (!reap.IsCompleted)
                {
                    await Task.WhenAny(reap, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                }

                throw;
            }
            finally
            {
                if (gateFd >= 0) pty_close(gateFd);
            }
        }

        internal static async Task WaitForReadinessAsync(int pid, int gateFd, CancellationToken token)
        {
            // An inherited peer can accept a write after child death. Ask for a reply
            // without granting permission, independently of the shared poller.
            if (pty_request_ready(gateFd) != 0)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException($"Could not prepare PTY child {pid}: readiness request failed.");
            }

            long start = Stopwatch.GetTimestamp();
            int delay = 1;
            while (true)
            {
                // Check the deadline before the read, giving an already queued reply
                // one last chance even if the parent was descheduled for the whole interval.
                bool expired = Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(3);
                if (pty_check_ready(gateFd) == 0) return;
                int error = Marshal.GetLastPInvokeError();
                token.ThrowIfCancellationRequested();
                if (expired || (error != Unix.NativeIo.EAgain && error != Unix.NativeIo.EINTR))
                {
                    throw new InvalidOperationException($"Could not prepare PTY child {pid}: no readiness reply.");
                }

                await Task.Delay(delay, token).ConfigureAwait(false);
                delay = Math.Min(25, delay * 2);
            }
        }

        private static async Task ReapAbortedChildAsync(int pid)
        {
            int status = 0;
            int delay = 1;
            while (true)
            {
                int result = pty_waitpid(pid, ref status, WNOHANG);
                if (result == pid || (result < 0 && Marshal.GetLastPInvokeError() != Unix.NativeIo.EINTR)) return;
                await Task.Delay(delay).ConfigureAwait(false);
                delay = Math.Min(1000, delay * 2);
            }
        }

        // Cancel() cannot return between the final token check and the permission write.
        // Only that nonblocking write is inside the lock, never the callback or acknowledgement.
        internal sealed class ExecDecision(CancellationToken token, Action deny)
        {
            private readonly object sync = new();
            private bool released;

            internal CancellationTokenRegistration RegisterCancellation() =>
                token.UnsafeRegister(static state => ((ExecDecision)state!).Cancel(), this);

            private void Cancel()
            {
                lock (this.sync)
                {
                    if (!this.released) deny();
                }
            }

            internal void Release(Action send)
            {
                lock (this.sync)
                {
                    token.ThrowIfCancellationRequested();
                    send();
                    this.released = true;
                }
            }
        }

        private static void AbortSpawn(PtySpawnResult result)
        {
            const int EINTR = 4;
            int discardedStatus = 0;
            pty_kill(result.Pid, SIGKILL);
            pty_close(result.MasterFd);
            while (pty_waitpid(result.Pid, ref discardedStatus, 0) == -1 && Marshal.GetLastPInvokeError() == EINTR)
            {
            }
        }

        /// <remarks>
        /// The curated switch covered four values and rendered everything else as the bare number, so
        /// the interesting failures were exactly the ones it could not name. Win32Exception maps an
        /// errno through strerror on Unix, which names all of them. A NON-POSITIVE value is reported as
        /// such rather than translated: errno is never zero or negative, so seeing one means the result
        /// struct did not carry what it was expected to, and that is a different problem than whatever
        /// errno would have described.
        /// </remarks>
        private static string GetErrorMessage(int errno)
        {
            if (errno <= 0)
            {
                return $"not an errno ({errno}); the native result struct did not carry one";
            }

            return new System.ComponentModel.Win32Exception(errno).Message;
        }
    }
}
