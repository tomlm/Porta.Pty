// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Porta.Pty.Mac
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using static Porta.Pty.Mac.NativeMethods;

    /// <summary>
    /// Provides a pty connection for MacOS machines.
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
            IEnumerable<KeyValuePair<string, string>> environment = options.Environment ?? new Dictionary<string, string>();
            if (options.InheritEnvironment && !environment.Any(kvp => kvp.Key == "TERM"))
            {
                // What the shim's inheriting path added: an inherited environment always has a TERM.
                environment = environment.Append(new KeyValuePair<string, string>("TERM", "xterm-256color"));
            }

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
                { TermSpecialControlCharacter.VDSUSP, 25 },
                { TermSpecialControlCharacter.VSTATUS, 20 },
            };

            var term = new PtyTermios(
                inputFlag: TermInputFlag.ICRNL | TermInputFlag.IXON | TermInputFlag.IXANY | TermInputFlag.IMAXBEL | TermInputFlag.BRKINT | TermInputFlag.IUTF8,
                outputFlag: TermOuptutFlag.OPOST | TermOuptutFlag.ONLCR,
                controlFlag: TermConrolFlag.CREAD | TermConrolFlag.CS8 | TermConrolFlag.HUPCL,
                localFlag: TermLocalFlag.ICANON | TermLocalFlag.ISIG | TermLocalFlag.IEXTEN | TermLocalFlag.ECHO | TermLocalFlag.ECHOE | TermLocalFlag.ECHOK | TermLocalFlag.ECHOKE | TermLocalFlag.ECHOCTL,
                speed: TermSpeed.B38400,
                controlCharacters: controlCharacters);

            // Use native shim to spawn process - this avoids W^X issues
            // by performing fork+exec entirely in native code
            // The child gets exactly options.Environment. With InheritEnvironment, PtyProvider.SpawnAsync has already
            // merged the process environment with the given variables and removed those given an empty value, so
            // the shim must not start again from the native environ: a removed variable would come back from it.
            var result = pty_spawn_ex(options.App, terminalArgs, envp, options.Cwd, ref term, ref winSize, PTY_SPAWN_CLEAR_ENV);

            if (result.Pid == -1)
            {
                throw new InvalidOperationException(
                    $"pty_spawn failed for '{options.App}': error={result.Error} "
                    + $"({GetErrorMessage(result.Error)}), masterFd={result.MasterFd}, pid={result.Pid}");
            }

            int discardedStatus = 0;
            try
            {
                return Task.FromResult<IPtyConnection>(new PtyConnection(result.MasterFd, result.Pid, options.UseAsyncIo));
            }
            catch
            {
                // The child is already running and the controller already open, so a constructor
                // that refuses the connection would otherwise strand both.
                pty_kill(result.Pid, SIGKILL);
                pty_waitpid(result.Pid, ref discardedStatus, 0);
                pty_close(result.MasterFd);
                throw;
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
