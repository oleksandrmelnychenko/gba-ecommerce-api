using System;

namespace GBA.Search.Services;

public sealed class SearchBackendUnavailableException : Exception {
    public SearchBackendUnavailableException(string message)
        : base(message) {
    }

    public SearchBackendUnavailableException(string message, Exception innerException)
        : base(message, innerException) {
    }
}
