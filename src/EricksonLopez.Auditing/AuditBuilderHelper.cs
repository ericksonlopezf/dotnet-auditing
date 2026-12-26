// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace EricksonLopez.Auditing;

internal static class AuditBuilderHelper
{
    private sealed class DecoratedStoreRegistration
    {
        public ServiceDescriptor BaseDescriptor { get; }
        public ServiceDescriptor CurrentDescriptor { get; set; }

        public DecoratedStoreRegistration(ServiceDescriptor baseDescriptor, ServiceDescriptor currentDescriptor)
        {
            BaseDescriptor = baseDescriptor;
            CurrentDescriptor = currentDescriptor;
        }
    }

    public static void ApplyDecorators(IAuditBuilder builder)
    {
        var services = builder.Services;

        var config = FindLastInstance<AuditConfiguration>(services);
        var bufferOptions = FindLastInstance<BufferedAuditStoreOptions>(services);

        int storeIndex = -1;
        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(IAuditStore))
            {
                storeIndex = i;
                break;
            }
        }

        if (storeIndex < 0) return;

        var descriptor = services[storeIndex];
        var registration = FindRegistrationForDescriptor(services, descriptor);
        var baseDescriptor = registration?.BaseDescriptor ?? descriptor;

        bool enableSecurityAlerts = config?.EnableSecurityAlerts == true;
        bool enableIntegrity = config?.EnableIntegrityChain == true;
        bool enableBuffering = bufferOptions is not null;
        bool enableResilience = config is not null && config.DefaultFailureBehavior != AuditFailureBehavior.FailClosed;

        if (enableIntegrity)
        {
            services.TryAddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
            services.TryAddSingleton<HmacAuditIntegrityService>();
        }

        if (baseDescriptor.ImplementationType is { } baseImplType &&
            !enableSecurityAlerts &&
            !enableIntegrity &&
            !enableBuffering &&
            !enableResilience)
        {
            services[storeIndex] = baseDescriptor;
            if (registration is not null)
            {
                registration.CurrentDescriptor = baseDescriptor;
            }
            return;
        }

        // Preserve manually registered pre-decorated singletons/types when no additional layers are requested
        if (registration is null && IsAlreadySatisfiedManualDecorator(baseDescriptor, enableSecurityAlerts, enableIntegrity, enableBuffering, enableResilience))
        {
            return;
        }

        var decorated = BuildCanonicalPipelineDescriptor(
            services,
            baseDescriptor,
            config,
            bufferOptions,
            enableSecurityAlerts,
            enableIntegrity,
            enableBuffering,
            enableResilience);

        services[storeIndex] = decorated;

        if (registration is not null)
        {
            registration.CurrentDescriptor = decorated;
        }
        else
        {
            services.AddSingleton(new DecoratedStoreRegistration(baseDescriptor, decorated));
        }
    }

    private static ServiceDescriptor BuildCanonicalPipelineDescriptor(
        IServiceCollection services,
        ServiceDescriptor baseDescriptor,
        AuditConfiguration? config,
        BufferedAuditStoreOptions? bufferOptions,
        bool enableSecurityAlerts,
        bool enableIntegrity,
        bool enableBuffering,
        bool enableResilience)
    {
        if (baseDescriptor.ImplementationType is { } implType)
        {
            services.TryAddSingleton(implType);
        }

        return ServiceDescriptor.Singleton<IAuditStore>(sp =>
        {
            var store = ResolveBaseStore(sp, baseDescriptor);
            var existingTypes = CollectDecoratorTypes(store);

            // 1. SecurityAlert (innermost decorator: fires only after persistence succeeds)
            if (enableSecurityAlerts && !existingTypes.Contains(typeof(SecurityAlertAuditStoreDecorator)))
            {
                store = new SecurityAlertAuditStoreDecorator(
                    store,
                    sp.GetServices<IAuditSecurityAlertSink>(),
                    sp.GetService<TimeProvider>(),
                    sp.GetService<ILogger<SecurityAlertAuditStoreDecorator>>());
            }

            // 2. Integrity Chain (computes HMAC; sensitivity runs here only if buffering is disabled)
            if (enableIntegrity && !existingTypes.Contains(typeof(IntegrityAuditStoreDecorator)))
            {
                var sensitivityForIntegrity = enableBuffering
                    ? null
                    : sp.GetService<IAuditSensitivityPipeline>();

                store = new IntegrityAuditStoreDecorator(
                    store,
                    sp.GetRequiredService<HmacAuditIntegrityService>(),
                    sensitivityPipeline: sensitivityForIntegrity);
            }

            // 3. Buffering (sanitizes once before channel enqueue; Integrity inside skips redundant SanitizeAsync)
            if (enableBuffering && !existingTypes.Contains(typeof(BufferedAuditStoreDecorator)))
            {
                store = new BufferedAuditStoreDecorator(
                    store,
                    bufferOptions,
                    sp.GetService<ILogger<BufferedAuditStoreDecorator>>(),
                    sp.GetService<IAuditSensitivityPipeline>());
            }

            // 4. Resilience (outermost policy layer; forwards Dispose/IAsyncDisposable and bypasses buffer for FailClosed records)
            if (enableResilience && !existingTypes.Contains(typeof(ResilientAuditStoreDecorator)))
            {
                store = new ResilientAuditStoreDecorator(
                    store,
                    config!,
                    sp.GetService<ILogger<ResilientAuditStoreDecorator>>());
            }

            return store;
        });
    }

    private static IAuditStore ResolveBaseStore(IServiceProvider sp, ServiceDescriptor baseDescriptor)
    {
        if (baseDescriptor.ImplementationInstance is IAuditStore instance)
        {
            return instance;
        }

        if (baseDescriptor.ImplementationFactory is not null)
        {
            return (IAuditStore)baseDescriptor.ImplementationFactory(sp);
        }

        if (baseDescriptor.ImplementationType is not null)
        {
            return (IAuditStore)sp.GetRequiredService(baseDescriptor.ImplementationType);
        }

        throw new InvalidOperationException("Unsupported IAuditStore ServiceDescriptor registration.");
    }

    private static bool IsAlreadySatisfiedManualDecorator(
        ServiceDescriptor descriptor,
        bool enableSecurityAlerts,
        bool enableIntegrity,
        bool enableBuffering,
        bool enableResilience)
    {
        if (descriptor.ImplementationInstance is IAuditStore instance)
        {
            var types = CollectDecoratorTypes(instance);
            if (types.Count == 0) return false;

            return (!enableSecurityAlerts || types.Contains(typeof(SecurityAlertAuditStoreDecorator)))
                && (!enableIntegrity || types.Contains(typeof(IntegrityAuditStoreDecorator)))
                && (!enableBuffering || types.Contains(typeof(BufferedAuditStoreDecorator)))
                && (!enableResilience || types.Contains(typeof(ResilientAuditStoreDecorator)));
        }

        if (descriptor.ImplementationType is { } implType)
        {
            if (implType == typeof(IntegrityAuditStoreDecorator))
            {
                return enableIntegrity && !enableSecurityAlerts && !enableBuffering && !enableResilience;
            }
            if (implType == typeof(BufferedAuditStoreDecorator))
            {
                return enableBuffering && !enableSecurityAlerts && !enableIntegrity && !enableResilience;
            }
            if (implType == typeof(SecurityAlertAuditStoreDecorator))
            {
                return enableSecurityAlerts && !enableIntegrity && !enableBuffering && !enableResilience;
            }
            if (implType == typeof(ResilientAuditStoreDecorator))
            {
                return enableResilience && !enableSecurityAlerts && !enableIntegrity && !enableBuffering;
            }
        }

        return false;
    }

    private static HashSet<Type> CollectDecoratorTypes(IAuditStore store)
    {
        var types = new HashSet<Type>();
        var current = store;
        while (current is IAuditStoreDecorator decorator)
        {
            types.Add(current.GetType());
            current = decorator.InnerStore;
        }
        return types;
    }

    private static DecoratedStoreRegistration? FindRegistrationForDescriptor(IServiceCollection services, ServiceDescriptor descriptor)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(DecoratedStoreRegistration) &&
                services[i].ImplementationInstance is DecoratedStoreRegistration reg &&
                ReferenceEquals(reg.CurrentDescriptor, descriptor))
            {
                return reg;
            }
        }

        return null;
    }

    private static T? FindLastInstance<T>(IServiceCollection services) where T : class
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(T) &&
                services[i].ImplementationInstance is T instance)
            {
                return instance;
            }
        }

        return null;
    }
}
