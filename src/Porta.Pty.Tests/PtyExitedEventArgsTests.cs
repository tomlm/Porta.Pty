// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

namespace Porta.Pty.Tests
{
    using System.Linq;
    using System.Reflection;

    /// <summary>
    /// <see cref="PtyExitedEventArgs"/> is the payload of <see cref="IPtyConnection.ProcessExited"/>, so a
    /// custom <see cref="IPtyConnection"/> outside this library (an SSH channel adapter, a test double)
    /// has to be able to construct one to raise the event (issue #50).
    /// </summary>
    [TestClass]
    public class PtyExitedEventArgsTests
    {
        [TestMethod]
        public void ExitCodeConstructor_SetsExitCodeAndNoSignal()
        {
            var args = new PtyExitedEventArgs(3);

            args.ExitCode.Should().Be(3);
            args.ExitSignal.Should().Be(0);
        }

        [TestMethod]
        public void ExitSignalConstructor_SetsBoth()
        {
            var args = new PtyExitedEventArgs(0, 9);

            args.ExitCode.Should().Be(0);
            args.ExitSignal.Should().Be(9);
        }

        /// <summary>
        /// This project has InternalsVisibleTo on the library, so the constructions above compile even
        /// when the constructors are internal. Only this check fails if they stop being public.
        /// </summary>
        [TestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public void Constructors_ArePublic(int intParameters)
        {
            var parameters = Enumerable.Repeat(typeof(int), intParameters).ToArray();
            var ctor = typeof(PtyExitedEventArgs).GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, parameters);

            // Null (no such constructor) fails here too.
            (ctor?.IsPublic).Should().BeTrue();
        }
    }
}
