using System;

namespace BveDevBridge
{
    /// <summary>Error with a stable, English, machine-readable code (see README "Error codes").</summary>
    internal sealed class BridgeException : Exception
    {
        public string Code { get; }

        public BridgeException(string code, string message) : base(message)
        {
            Code = code;
        }

        internal static class Codes
        {
            public const string BadRequest = "BAD_REQUEST";
            public const string Expired = "EXPIRED";
            public const string Unsupported = "UNSUPPORTED_COMMAND";
            public const string NoScenario = "NO_SCENARIO";
            public const string OutOfRange = "OUT_OF_RANGE";
            public const string NotFound = "NOT_FOUND";
            public const string Ambiguous = "AMBIGUOUS";
            public const string ReadbackMismatch = "READBACK_MISMATCH";
            public const string StateUnchanged = "STATE_UNCHANGED";
            public const string Busy = "BUSY";
            public const string TooLarge = "RESPONSE_TOO_LARGE";
            public const string Capture = "CAPTURE_FAILED";
            public const string Internal = "INTERNAL";
        }
    }
}
