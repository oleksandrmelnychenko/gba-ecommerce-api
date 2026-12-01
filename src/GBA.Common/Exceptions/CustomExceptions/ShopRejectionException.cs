using System;

namespace GBA.Common.Exceptions.CustomExceptions;

public sealed class ShopRejectionException : Exception {
    public ShopRejectionException(ShopRejection rejection, string detail = null, string subject = null)
        : base(detail ?? rejection?.Code) {
        Rejection = rejection ?? throw new ArgumentNullException(nameof(rejection));
        Subject = subject;
    }

    public ShopRejection Rejection { get; }

    public string Subject { get; }
}
