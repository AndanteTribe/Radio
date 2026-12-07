#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Radio
{
    [ExcludeFromCodeCoverage]
    internal static class ThrowHelper
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNull(object? value, string paramName)
        {
            if (value is null)
            {
                ThrowArgumentNull(paramName);
            }
        }

        // Use Unity's null comparison so a destroyed clip is rejected as well.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNull(UnityEngine.Object? value, string paramName)
        {
            if (value == null)
            {
                ThrowArgumentNull(paramName);
            }
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowArgumentNull(string paramName) => throw new ArgumentNullException(paramName);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfVolumeOutOfRange(float volume, [CallerArgumentExpression("volume")] string paramName = "")
        {
            if (0 < volume && volume <= 1.0f)
            {
                return;
            }
            ThrowArgumentOutOfRangeException(paramName);

            static void ThrowArgumentOutOfRangeException(string paramName)
                => throw new ArgumentOutOfRangeException(paramName, "Volume must be greater than 0 and less than or equal to 1.");
        }
    }
}