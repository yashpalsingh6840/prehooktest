// Data/AggregateAccumulators.cs
using System.Numerics;
namespace Etl.Core.Data;

/// <summary>Incremental equivalents of the LINQ aggregate expressions the generator used to emit over a
/// materialized group. Each type's result equals the LINQ form exactly (pinned by AggregateAccumulatorTests).</summary>
public sealed class CountNonNull { public long Value { get; private set; } public void Add(object? v) { if (v is not null) Value++; } }
public sealed class CountAll { public long Value { get; private set; } public void Add() => Value++; }
public sealed class CountDistinct<T> where T : notnull
{
    private readonly HashSet<T> _seen = new();
    public long Value => _seen.Count;
    public void Add(T? v) { if (v is not null) _seen.Add(v); }
}
public sealed class Sum<T> where T : struct, INumber<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is { } x) Value = checked((Value ?? T.Zero) + x); }
}
public sealed class AverageDouble<T> where T : struct, INumber<T>
{
    private double _sum; private long _n;
    public double? Value => _n == 0 ? null : _sum / _n;
    public void Add(T? v) { if (v is { } x) { _sum += double.CreateChecked(x); _n++; } }
}
public sealed class AverageDecimal
{
    private decimal _sum; private long _n;
    public decimal? Value => _n == 0 ? null : _sum / _n;
    public void Add(decimal? v) { if (v is { } x) { _sum += x; _n++; } }
}
public sealed class Min<T> where T : struct, IComparable<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is { } x && (Value is null || x.CompareTo(Value.Value) < 0)) Value = x; }
}
public sealed class Max<T> where T : struct, IComparable<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is { } x && (Value is null || x.CompareTo(Value.Value) > 0)) Value = x; }
}
public sealed class MinRef<T> where T : class, IComparable<T>   // string Min/Max
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is not null && (Value is null || string.CompareOrdinal(v.ToString(), Value.ToString()) < 0)) Value = v; }
}
public sealed class MaxRef<T> where T : class, IComparable<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is not null && (Value is null || string.CompareOrdinal(v.ToString(), Value.ToString()) > 0)) Value = v; }
}
