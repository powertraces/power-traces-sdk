# PowerTraces.Abp

Service tracing for [ABP Framework](https://abp.io) apps: a span for every call to your
application services, domain services and other ABP services, through ABP's own interceptors.

PowerTraces' `AddServiceTracing<T>()` and `AddAssemblyTracing<T>()` wrap services behind their
interfaces. In an ABP app that misses most calls: ABP's auto API controllers resolve each
application service by its class, and services are often injected by class too, so the interface
wrapper never sees those calls. This package makes the same two calls work through ABP's
interceptors instead.

## Setting it up

The app must use Autofac (`builder.Host.UseAutofac()`), as ABP's interceptors need it. Add the
module to your `[DependsOn]`, then say what to trace:

```csharp
[DependsOn(typeof(PowerTracesAbpModule), /* ... */)]
public class MyAppHttpApiHostModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.AddPowerTraces(context.Services.GetConfiguration())
            .AddAssemblyTracing<MyAppApplicationModule>()   // every service of MyApp.Application
            .AddAssemblyTracing<MyAppDomainModule>()        // and of MyApp.Domain
            .AddServiceTracing<IPaymentGateway>();          // or one service, by interface or class
    }
}
```

The tracing calls can go in any module, or in `Program.cs` before or after
`AddApplicationAsync`: ABP applies them when the container is built.

## What gets a span

- **Auto API controller calls**: every action of a traced application service, virtual or not,
  as `{Class}.{Method}` (`BookAppService.GetAsync`), a child of the request's span.
- **Calls between services**: through an interface, or to a service injected by its class (then
  only `virtual` methods, as with every ABP interceptor), each as a child of the caller's span.
- **Failures** mark the span as an error and record the exception, with source snapshots when
  `.AddSourceSnapshots()` is on.

A call made through an auto API controller gets one span, not one from the controller and another
from the interceptor.

`Exclude`, `RecordArguments`, `HiddenArguments` and the other settings work as without ABP (see the
[main README](https://github.com/powertraces/power-traces-sdk#tracing-your-own-services)). Not
traced: sealed or abstract classes, modules, EF Core `DbContext`s, and the types ABP leaves out of
interception (MVC controllers, Razor pages and the like).

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
