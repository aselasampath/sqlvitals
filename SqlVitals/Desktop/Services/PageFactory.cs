using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Extensions.DependencyInjection;
using SqlVitals.Desktop.Controls;
using SqlVitals.Desktop.ViewModels;
using SqlVitals.Engine.Repositories;

namespace SqlVitals.Desktop.Services;

/// <summary>A page and its view model, as the page factory made them.</summary>
public sealed record PageInstance(Page View, PageViewModel ViewModel);

/// <summary>
/// How the container makes one page (#183): its tag in <see cref="PageCatalog"/>, its type, and
/// how to build the view and find its view model. <see cref="PageRegistrations"/> holds them all.
/// </summary>
public sealed record PageRegistration(string Tag, Type ViewType, Func<IServiceProvider, PageArgs, PageInstance> Create);

/// <summary>Makes pages with their view models (#183).</summary>
public interface IPageFactory
{
    /// <summary>
    /// The page for a tag in <see cref="PageCatalog"/>, its view model its <c>DataContext</c> and
    /// ready to run: the window calls <see cref="PageViewModel.OnNavigatedToAsync"/> once it shows
    /// the page, and <see cref="PageViewModel.OnNavigatedFrom"/> when it leaves it.
    /// </summary>
    /// <exception cref="ArgumentException">No page is registered for <paramref name="tag"/>.</exception>
    PageInstance Create(string tag, PageArgs args);

    /// <summary>The tags it can make.</summary>
    IReadOnlyCollection<string> Tags { get; }
}

/// <summary>The <see cref="IPageFactory"/> over the container's <see cref="PageRegistration"/>s.</summary>
public sealed class PageFactory(IServiceProvider services, IShellStatus shell, IRefreshScheduler scheduler) : IPageFactory
{
    private readonly Dictionary<string, PageRegistration> _pages =
        services.GetServices<PageRegistration>().ToDictionary(r => r.Tag, StringComparer.Ordinal);

    public IReadOnlyCollection<string> Tags => _pages.Keys;

    public PageInstance Create(string tag, PageArgs args)
    {
        if (!_pages.TryGetValue(tag, out var registration))
            throw new ArgumentException($"No page is registered for \"{tag}\": add it to PageRegistrations.", nameof(tag));

        // Every query the page starts ends when the page is left (#167).
        var lifetime = new PageLifetime();
        var page = registration.Create(services, args with { Repo = new LifetimeRepository(args.Repo, () => lifetime.Token) });
        // The source chip (#257): whether the page always reads live, and the connection's name for its tooltip.
        page.ViewModel.Connect(tag, shell, scheduler, lifetime, services.GetService<IPageCachePolicy>(), args.ConnectionName);
        page.View.DataContext = page.ViewModel;
        // Its empty grids and its verdict say "Loading…" until it has read (#117).
        page.View.SetBinding(LoadingPlaceholder.StateProperty,
            new Binding(nameof(PageViewModel.LoadState)) { Source = page.ViewModel, Mode = BindingMode.OneWay });
        return page;
    }
}
