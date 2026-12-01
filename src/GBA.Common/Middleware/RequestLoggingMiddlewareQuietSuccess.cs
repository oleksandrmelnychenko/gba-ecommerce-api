using System;

namespace GBA.Common.Middleware;

[AttributeUsage(AttributeTargets.Method)]
public sealed class LogSuccessAtDebugAttribute : Attribute;
