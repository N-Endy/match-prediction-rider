using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;

namespace MatchPredictor.Application.Services;

public class DependencyInjectionFilterProvider : IJobFilterProvider
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IReadOnlyDictionary<Type, Type> _interfaceImplementations;

    public DependencyInjectionFilterProvider(
        IServiceProvider serviceProvider,
        IReadOnlyDictionary<Type, Type>? interfaceImplementations = null)
    {
        _serviceProvider = serviceProvider;
        _interfaceImplementations = interfaceImplementations ?? new Dictionary<Type, Type>();
    }

    public IEnumerable<JobFilter> GetFilters(Job job)
    {
        // Preserve all built-in Hangfire filter providers (GlobalJobFilters, AutomaticRetry,
        // ContinuationsSupportAttribute, CaptureCulture, StatisticsHistory, and JobFilterAttributes).
        foreach (var filter in JobFilterProviders.Providers.GetFilters(job))
        {
            yield return filter;
        }

        // Jobs are commonly enqueued via domain interfaces (e.g. IAnalyzerService, IBetslipGenerationService)
        // while [DisableConcurrentExecution] and [AutomaticRetry] live on the concrete implementation so
        // MatchPredictor.Domain stays dependency-free. Surface those concrete attributes here.
        if (job?.Type is { IsInterface: true } &&
            _interfaceImplementations.TryGetValue(job.Type, out var implementationType))
        {
            foreach (var attr in implementationType.GetCustomAttributes<JobFilterAttribute>(inherit: true))
            {
                yield return new JobFilter(attr, JobFilterScope.Type, null);
            }

            var targetMethod = ResolveConcreteMethod(job.Type, implementationType, job.Method);
            if (targetMethod is not null)
            {
                foreach (var attr in targetMethod.GetCustomAttributes<JobFilterAttribute>(inherit: true))
                {
                    yield return new JobFilter(attr, JobFilterScope.Method, null);
                }
            }
        }

        yield return new JobFilter(
            _serviceProvider.GetRequiredService<LogFailureAttribute>(),
            JobFilterScope.Global,
            null
        );
    }

    private static MethodInfo? ResolveConcreteMethod(Type interfaceType, Type implementationType, MethodInfo? interfaceMethod)
    {
        if (interfaceMethod is null)
        {
            return null;
        }

        try
        {
            var map = implementationType.GetInterfaceMap(interfaceType);
            for (var i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i] == interfaceMethod)
                {
                    return map.TargetMethods[i];
                }
            }
        }
        catch (ArgumentException)
        {
            // Implementation type does not implement the interface.
        }

        return null;
    }
}
