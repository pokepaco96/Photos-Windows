using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace PhotosWindows.Integration.Tests.Support;

/// <summary>
/// Wraps a service so a test can run code (or throw) just before one of its methods, without a hand-written double of
/// the whole interface.
/// </summary>
public class Intercept<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private Action<string, object?[]> _before = null!;

    public static T Wrap(T inner, Action<string, object?[]> before)
    {
        var proxy = Create<T, Intercept<T>>();
        var self = (Intercept<T>)(object)proxy;
        self._inner = inner;
        self._before = before;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        _before(targetMethod!.Name, args ?? []);
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }
}

public static class InterceptExtensions
{
    /// <summary>Replaces the registered <typeparamref name="T"/> with a wrapped one.</summary>
    public static void Intercept<T>(this IServiceCollection services, Action<string, object?[]> before) where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.AddSingleton(p => Support.Intercept<T>.Wrap(
            (T)(original.ImplementationInstance ?? original.ImplementationFactory?.Invoke(p) ?? ActivatorUtilities.CreateInstance(p, original.ImplementationType!)), before));
    }
}
