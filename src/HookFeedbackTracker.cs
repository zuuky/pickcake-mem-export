using System;

namespace PixCakeMemExport
{
    /// <summary>
    /// Tracks text that was written as a result of a HOOK action. Once the live
    /// process/HOOK status changes, that old action message is no longer valid and
    /// the UI clears it instead of showing a stale 'injected' result next to a
    /// current 'not injected' status.
    /// </summary>
    public sealed class HookFeedbackTracker
    {
        private string lastStatusText;
        private string ownedMessage;
        private string ownedError;

        public void ResetActionFeedback()
        {
            ownedMessage = null;
            ownedError = null;
        }

        public void TrackActionFeedback(string message, string error)
        {
            ownedMessage = message;
            ownedError = error;
        }

        public void ObserveStatus(string statusText, bool hasSession, string currentMessage, string currentError,
            out bool clearMessage, out bool clearError)
        {
            clearMessage = false;
            clearError = false;
            bool changed = !string.Equals(statusText, lastStatusText, StringComparison.Ordinal);
            lastStatusText = statusText;
            if (!changed || hasSession) return;
            if (ownedMessage != null && string.Equals(currentMessage, ownedMessage, StringComparison.Ordinal))
            {
                clearMessage = true;
                ownedMessage = null;
            }
            if (ownedError != null && string.Equals(currentError, ownedError, StringComparison.Ordinal))
            {
                clearError = true;
                ownedError = null;
            }
        }
    }
}