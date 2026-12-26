using System;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class CcMathTests
{
    [Fact]
    public void AgreesWithDoublePrecision()
    {
        for (int i = 1; i <= 4000; ++i)
        {
            float x = i * 0.01f;
            Near(Math.Exp(-x), CcMath.Exp(-x));
            Near(Math.Log(x), CcMath.Log(x));
            Near(Math.Cos(x), CcMath.Cos(x));
            Near(Math.Atan(x), CcMath.Atan(x));
            Near(Math.Sqrt(x), CcMath.Sqrt(x));
        }
    }

    private static void Near(double expected, float actual)
    {
        float rounded = (float)expected;
        Assert.InRange(actual, MathF.BitDecrement(rounded), MathF.BitIncrement(rounded));
    }
}
