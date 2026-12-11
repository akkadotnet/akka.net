using System;
using System.Diagnostics;

namespace Akka.MultiNode.RemoteHost
{
    public class RemoteHostOptions
    {
        internal RemoteHostOptions(ProcessStartInfo psi)
        {
            StartInfo = psi;
        }

        public ProcessStartInfo StartInfo { get; }

        public Action<Process> OnExit { get; set; }

#nullable enable

        /// <summary>
        /// Receives each stdout line and a null value at end of stream.
        /// </summary>
        public Action<string?>? OutputDataReceived { get; set; }

        /// <summary>
        /// Receives each stderr line and a null value at end of stream.
        /// </summary>
        public Action<string?>? ErrorDataReceived { get; set; }
    }
}
