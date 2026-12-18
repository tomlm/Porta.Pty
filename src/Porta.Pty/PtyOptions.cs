// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Porta.Pty
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Options for spawning a new pty process.
    /// </summary>
    public class PtyOptions
    {
        /// <summary>
        /// Gets or sets the terminal name.
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// Gets or sets the number of initial rows.
        /// </summary>
        public int Rows { get; set; }

        /// <summary>
        /// Gets or sets the number of initial columns.
        /// </summary>
        public int Cols { get; set; }

        /// <summary>
        /// Gets or sets the working directory for the spawned process.
        /// </summary>
        public string Cwd { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the path to the process to be spawned.
        /// </summary>
        public string App { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the command line arguments to the process.
        /// </summary>
        public string[] CommandLine { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Gets or sets a value indicating whether command line arguments must be quoted.
        /// <c>false</c>, the default, means that the arguments must be quoted and quotes inside escaped then concatenated with spaces.
        /// <c>true</c> means that the arguments must not be quoted and just concatenated with spaces.
        /// </summary>
        public bool VerbatimCommandLine { get; set; }

        /// <summary>
        /// Gets or sets the process' environment variables.
        /// </summary>
        public IDictionary<string, string> Environment { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// Gets or sets a value indicating whether the process starts from this process's environment,
        /// with <see cref="Environment"/> applied on top. On by default.
        /// </summary>
        /// <remarks>
        /// When false, the process gets exactly <see cref="Environment"/> and nothing else: no parent
        /// variables, and none of the defaults this library otherwise adds (such as <c>TERM</c>), so set
        /// whatever the program needs, <c>PATH</c> and <c>TERM</c> included. An empty value then sets the
        /// variable to the empty string. When true, as before, an empty value removes the variable.
        /// </remarks>
        public bool InheritEnvironment { get; set; } = true;

        /// <summary>
        /// Gets or sets an optional Linux-only callback run in the parent with the child PID and
        /// spawn cancellation token before the child may execute the requested program.
        /// </summary>
        /// <remarks>
        /// Supply a single delegate. Compose multiple operations inside it and await them all.
        /// After success, cancellation and the permission write are serialized. If cancellation
        /// wins, or the callback throws, the spawn aborts. Once permission wins, cancellation
        /// has no effect. After the callback, the native child must report readiness within
        /// three seconds. Watcher setup completes before the final permission byte. A successful
        /// spawn does not guarantee exec success.
        /// The callback must honor cancellation, use a finite deadline and finish all work
        /// involving the PID before returning. The library waits for it to settle even on
        /// cancellation so the PID cannot be reused meanwhile.
        /// Leave collection of this child to Porta.Pty. The host must not enable automatic child
        /// reaping or collect this PID independently. Do not wait for the program in the callback.
        /// Keep standard descriptors 0 through 2 open and stable during spawn. The gated child
        /// needs close_range or a readable /proc/self/fd to verify descriptor cleanup. Other
        /// forks must leave inherited gate sockets alone. The protocol does not authenticate peers.
        /// A separate child PID namespace requires pidfd_open on the parent. Do not suspend the
        /// child. While waiting, it uses a temporary SIGCONT on spawning-thread exit to check
        /// parent liveness. A child stopped before it arms that wakeup or frozen externally
        /// cannot check for parent loss until allowed to run again.
        /// Setting this on another platform or with an older Linux shim fails the spawn.
        /// </remarks>
        public Func<int, CancellationToken, Task>? BeforeLinuxExecAsync { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether reads and writes should complete without holding
        /// a thread. Off by default.
        /// </summary>
        /// <remarks>
        /// The same guarantee on every platform, which is the only thing that makes it worth being
        /// one option rather than two: with this set, awaiting ReadAsync on an idle session occupies
        /// no thread, so a process can hold many sessions open at a cost that does not scale with
        /// how many of them are quiet.
        ///
        /// How that is achieved differs. Unix puts the controller into non-blocking mode and shares
        /// one poll(2) loop, plus one reaper in place of a waitpid thread per child. Windows uses
        /// overlapped pipes and the I/O completion port. What a caller can rely on does not differ,
        /// and both are implemented -- an earlier revision of this documentation promised the
        /// guarantee on Windows before it was true.
        ///
        /// Opt-in because it changes the I/O path underneath every existing consumer. The default
        /// path is unchanged: a blocking descriptor, and ReadAsync serviced by the thread pool.
        ///
        /// Needs Linux 5.3 or newer, for the pidfd_open used to watch a child exit; spawning with
        /// this set throws PlatformNotSupportedException on anything older rather than quietly
        /// falling back to something slower. Of the distributions .NET 10 supports, only RHEL 8
        /// ships an older kernel. macOS and Windows have no such floor.
        ///
        /// Synchronous Read and Write keep working either way, and still block the calling thread.
        /// This is about what ASYNC costs, not about removing the sync API.
        /// </remarks>
        public bool UseAsyncIo { get; set; }
    }
}
