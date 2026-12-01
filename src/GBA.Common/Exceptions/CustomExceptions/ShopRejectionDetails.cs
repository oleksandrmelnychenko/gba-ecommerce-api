using System.Text.Json.Serialization;

namespace GBA.Common.Exceptions.CustomExceptions;

public sealed record ShopRejectionDetails(
    string Code,
    bool Retryable,
    bool OrderCreated,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Subject);
