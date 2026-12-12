using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

// Port of mediator.sb. MediatR is a package (and now a commercial one), so
// this is its dispatch written out over Microsoft.Extensions.DependencyInjection,
// as MediatR 12 has it: a wrapper per request type, made once and cached, that
// asks the scope for the request's handler and its behaviours and nests them;
// notifications told to each handler in turn (ForeachAwaitPublisher).
[Benchmark("library/mediator")]
static class LibraryMediator {
    interface IRequest<TResponse> { }

    interface IRequestHandler<TRequest, TResponse> where TRequest : IRequest<TResponse> {
        Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
    }

    delegate Task<TResponse> RequestHandlerDelegate<TResponse>();

    interface IPipelineBehavior<TRequest, TResponse> {
        Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken);
    }

    interface INotification { }

    interface INotificationHandler<TNotification> where TNotification : INotification {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    abstract class RequestHandlerWrapper<TResponse> {
        public abstract Task<TResponse> Handle(IRequest<TResponse> request, IServiceProvider services, CancellationToken cancellationToken);
    }

    sealed class RequestHandlerWrapperImpl<TRequest, TResponse> : RequestHandlerWrapper<TResponse> where TRequest : IRequest<TResponse> {
        public override Task<TResponse> Handle(IRequest<TResponse> request, IServiceProvider services, CancellationToken cancellationToken) {
            Task<TResponse> Handler() => services.GetRequiredService<IRequestHandler<TRequest, TResponse>>().Handle((TRequest)request, cancellationToken);

            return services.GetServices<IPipelineBehavior<TRequest, TResponse>>()
                .Reverse()
                .Aggregate((RequestHandlerDelegate<TResponse>)Handler, (next, pipeline) => () => pipeline.Handle((TRequest)request, next, cancellationToken))();
        }
    }

    sealed class Mediator(IServiceProvider services) {
        static readonly ConcurrentDictionary<Type, object> wrappers = new();

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) {
            var wrapper = (RequestHandlerWrapper<TResponse>)wrappers.GetOrAdd(request.GetType(), static type =>
                Activator.CreateInstance(typeof(RequestHandlerWrapperImpl<,>).MakeGenericType(type, typeof(TResponse)))!);
            return wrapper.Handle(request, services, cancellationToken);
        }

        public async Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification {
            foreach (var handler in services.GetServices<INotificationHandler<TNotification>>()) {
                await handler.Handle(notification, cancellationToken);
            }
        }
    }

    sealed record Add(long Value) : IRequest<long>;

    sealed class AddHandler : IRequestHandler<Add, long> {
        public Task<long> Handle(Add request, CancellationToken cancellationToken) => Task.FromResult(request.Value + 1);
    }

    sealed class Counted {
        public long Calls;
    }

    sealed class Counting<TRequest, TResponse>(Counted counted) : IPipelineBehavior<TRequest, TResponse> {
        public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) {
            Interlocked.Increment(ref counted.Calls);
            return next();
        }
    }

    sealed record Added(long Value) : INotification;

    sealed class Tally(Counted counted) : INotificationHandler<Added> {
        public Task Handle(Added notification, CancellationToken cancellationToken) {
            Interlocked.Add(ref counted.Calls, notification.Value);
            return Task.CompletedTask;
        }
    }

    public static Func<string> Setup() {
        var counted = new Counted();
        var services = new ServiceCollection();
        services.AddSingleton(counted);
        services.AddScoped<Mediator>();
        services.AddTransient<IRequestHandler<Add, long>, AddHandler>();
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(Counting<,>));
        services.AddTransient<INotificationHandler<Added>, Tally>();
        services.AddTransient<INotificationHandler<Added>, Tally>();
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = false });
        return () => Run(provider, counted).GetAwaiter().GetResult();
    }

    static async Task<string> Run(ServiceProvider provider, Counted counted) {
        var start = Interlocked.Read(ref counted.Calls);
        long total = 0;
        await using (var scope = provider.CreateAsyncScope()) {
            var mediator = scope.ServiceProvider.GetRequiredService<Mediator>();
            for (var i = 0; i < 10000; i++) {
                var sum = await mediator.Send(new Add(i));
                await mediator.Publish(new Added(sum & 7));
                total += sum;
            }
        }

        return $"{total} {Interlocked.Read(ref counted.Calls) - start}";
    }
}
