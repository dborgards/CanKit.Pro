#if NETSTANDARD2_0
using System;

namespace System.Diagnostics.CodeAnalysis;

// Supply the same nullable flow contract on both targets.
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class NotNullWhenAttribute : Attribute
{
    public NotNullWhenAttribute(bool returnValue) => ReturnValue = returnValue;
    public bool ReturnValue { get; }
}
#endif
