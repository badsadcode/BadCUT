using System.Globalization;

namespace NoorCut.Core.Time;

/// <summary>
/// An exact fraction (always normalized, denominator positive). Used for frame rates,
/// stream timebases and anything else that must not drift.
/// </summary>
public readonly struct Rational : IEquatable<Rational>, IComparable<Rational>
{
    public long Num { get; }
    public long Den { get; }

    public Rational(long num, long den)
    {
        if (den == 0) throw new DivideByZeroException("Rational denominator cannot be zero.");
        if (den < 0) { num = -num; den = -den; }
        long g = Gcd(Math.Abs(num), den);
        if (g > 1) { num /= g; den /= g; }
        Num = num;
        Den = den == 0 ? 1 : den;
    }

    public static Rational FromInt(long v) => new(v, 1);

    public double ToDouble() => Den == 0 ? 0 : (double)Num / Den;

    public bool IsZero => Num == 0;

    public static long Gcd(long a, long b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a == 0 ? 1 : a;
    }

    public static Rational operator *(Rational a, Rational b) =>
        new(checked(a.Num * b.Num), checked(a.Den * b.Den));

    public static Rational operator /(Rational a, Rational b) =>
        new(checked(a.Num * b.Den), checked(a.Den * b.Num));

    public Rational Inverse() => new(Den, Num);

    public bool Equals(Rational o) => Num == o.Num && Den == o.Den;
    public override bool Equals(object? obj) => obj is Rational r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(Num, Den);
    public static bool operator ==(Rational a, Rational b) => a.Equals(b);
    public static bool operator !=(Rational a, Rational b) => !a.Equals(b);

    public static bool operator <(Rational a, Rational b) => a.CompareTo(b) < 0;
    public static bool operator >(Rational a, Rational b) => a.CompareTo(b) > 0;

    public int CompareTo(Rational o) => ((Int128)Num * o.Den).CompareTo((Int128)o.Num * Den);

    /// <summary>"30000/1001" or "60" style. Round-trips through <see cref="Parse"/>.</summary>
    public override string ToString() =>
        Den == 1 ? Num.ToString(CultureInfo.InvariantCulture)
                 : $"{Num.ToString(CultureInfo.InvariantCulture)}/{Den.ToString(CultureInfo.InvariantCulture)}";

    public static Rational Parse(string s)
    {
        if (!TryParse(s, out var r)) throw new FormatException($"Not a rational number: '{s}'");
        return r;
    }

    public static bool TryParse(string? s, out Rational value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        int slash = s.IndexOfAny(['/', ':']);
        if (slash > 0)
        {
            if (long.TryParse(s[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) &&
                long.TryParse(s[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d != 0)
            {
                value = new Rational(n, d);
                return true;
            }
            return false;
        }
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            value = new Rational(whole, 1);
            return true;
        }
        // Decimal like "29.97" -> snap to the well-known NTSC rates, otherwise use millis precision.
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl) && dbl > 0)
        {
            value = FrameRates.FromApproximate(dbl);
            return true;
        }
        return false;
    }
}
