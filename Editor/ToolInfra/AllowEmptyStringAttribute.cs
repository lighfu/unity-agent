using System;
using System.Reflection;

namespace AjisaiFlow.UnityAgent.Editor
{
    // The argument must still be present. Only the literal empty string is allowed.
    [AttributeUsage(AttributeTargets.Parameter)]
    internal sealed class AllowEmptyStringAttribute : Attribute
    {
        internal static bool RejectsValue(ParameterInfo parameter, string value) =>
            !parameter.HasDefaultValue && parameter.ParameterType == typeof(string)
            && string.IsNullOrWhiteSpace(value)
            && !(value == "" && parameter.IsDefined(typeof(AllowEmptyStringAttribute), false));
    }
}
