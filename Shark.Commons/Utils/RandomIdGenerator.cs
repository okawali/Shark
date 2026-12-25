using System.Security.Cryptography;
using System.Threading;

namespace Shark.Utils
{
    public static class RandomIdGenerator
    {
        /// <summary>
        /// Generates a cryptographically random, strictly positive non-zero 32-bit identifier.
        /// Thread-safe across all concurrent callers.
        /// </summary>
        public static int NewId() => RandomNumberGenerator.GetInt32(1, int.MaxValue);

        /// <summary>
        /// Atomically allocates the next strictly positive non-zero stream identifier using lock-free
        /// increment, safely wrapping around <see cref="int.MaxValue"/> without ever returning <c>0</c>
        /// or negative values.
        /// </summary>
        public static int NextStreamId(ref int state)
        {
            while (true)
            {
                int next = Interlocked.Increment(ref state) & int.MaxValue;
                if (next != 0)
                {
                    return next;
                }
            }
        }
    }
}
