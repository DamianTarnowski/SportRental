using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Services;

namespace SportRental.Client.Layout;

/// <summary>One set of subscriptions per interactive navigation root, including its mobile drawer.</summary>
public abstract class MarketplaceNavigation : CatalogPageBase, IAsyncDisposable
{
    [Inject] private ICartService Cart { get; set; } = null!;
    [Inject] private ClientThemeService Theme { get; set; } = null!;
    [Inject] private AuthService Auth { get; set; } = null!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = null!;
    [Inject] protected NavigationManager Navigation { get; set; } = null!;
    [Inject] protected IJSRuntime JS { get; set; } = null!;
    [CascadingParameter] private Task<AuthenticationState>? Authentication { get; set; }

    private int _accountVersion;
    protected bool Disposed { get; private set; }
    protected bool DrawerOpen { get; private set; }
    protected bool UserMenuOpen { get; private set; }
    protected bool LoggingOut { get; private set; }
    protected bool IsAuthenticated { get; private set; }
    protected bool Dark => Theme.IsDarkMode;
    protected int CartCount => Cart.GetCart().TotalItems;

    // Interactive navigation and page content can run in separate renderers.
    // The URL is the shared source of truth, including browser history.
    protected string CatalogLink(bool map)
    {
        var path = Navigation.ToBaseRelativePath(Navigation.Uri).Split('?', '#')[0].TrimEnd('/');
        var details = path.StartsWith("products/", StringComparison.OrdinalIgnoreCase) &&
                      Guid.TryParse(path.AsSpan("products/".Length), out _);
        if (!details && !path.Equals(map ? "products" : "map", StringComparison.OrdinalIgnoreCase))
            return map ? "map" : "products";
        var filter = ReadCatalogFilters(out _);
        return map ? filter.ToMapPath() : filter.ToCatalogPath();
    }

    protected override Task OnInitializedAsync()
    {
        Theme.OnChanged += Refresh;
        Cart.CartChanged += OnCartChanged;
        Navigation.LocationChanged += OnLocationChanged;
        AuthState.AuthenticationStateChanged += OnAccountChanged;

#pragma warning disable BL0013 // Standalone interactive roots may not have a cascading state.
        return ReadAccountAsync(Authentication ?? AuthState.GetAuthenticationStateAsync());
#pragma warning restore BL0013
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || Disposed)
            return;
        await Cart.EnsureLoadedAsync();
        if (Disposed)
            return;
        await Theme.InitializeAsync(JS);
        if (Disposed)
            return;
        await OnReadyAsync();
        if (!Disposed)
            StateHasChanged();
    }

    protected virtual Task OnReadyAsync() => Task.CompletedTask;
    protected virtual Task OnUserChangedAsync(ClaimsPrincipal user) => Task.CompletedTask;
    protected virtual ValueTask DetachAsync() => ValueTask.CompletedTask;

    private async Task ReadAccountAsync(Task<AuthenticationState> state)
    {
        var version = ++_accountVersion;
        var user = (await state).User;
        if (Disposed || version != _accountVersion)
            return;
        IsAuthenticated = user.Identity?.IsAuthenticated == true;
        UserMenuOpen = false;
        await OnUserChangedAsync(user);
    }

    private void OnAccountChanged(Task<AuthenticationState> task) => Refresh(() => ReadAccountAsync(task));
    private void OnCartChanged(object? sender, EventArgs e) => Refresh();
    private void Refresh() => Refresh(null);

    protected void Refresh(Func<Task>? update)
    {
        if (Disposed)
            return;
        _ = InvokeAsync(async () =>
        {
            if (Disposed)
                return;
            try
            {
                if (update is not null)
                    await update();
                if (!Disposed)
                    StateHasChanged();
            }
            catch (Exception ex) when (Disposed && ex is ObjectDisposedException or OperationCanceledException or JSDisconnectedException)
            {
                // A notification was already in flight when the renderer closed.
            }
            catch (Exception ex)
            {
                await DispatchExceptionAsync(ex);
            }
        });
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        if (Disposed)
            return;
        DrawerOpen = UserMenuOpen = false;
        Refresh();
    }

    protected void ToggleDrawer() => DrawerOpen = !DrawerOpen;
    protected void CloseDrawer() => DrawerOpen = false;
    protected void ToggleUserMenu() => UserMenuOpen = !UserMenuOpen;
    protected void CloseUserMenu() => UserMenuOpen = false;
    protected Task ToggleThemeAsync() => Theme.ToggleAsync(JS);

    protected async Task LogoutAsync()
    {
        if (LoggingOut || Disposed)
            return;
        LoggingOut = true;
        UserMenuOpen = DrawerOpen = false;
        try
        {
            await Auth.LogoutAsync();
            if (!Disposed)
                Navigation.NavigateTo("home", forceLoad: true);
        }
        finally
        {
            LoggingOut = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Disposed)
            return;

        Disposed = true;
        Theme.OnChanged -= Refresh;
        Cart.CartChanged -= OnCartChanged;
        Navigation.LocationChanged -= OnLocationChanged;
        AuthState.AuthenticationStateChanged -= OnAccountChanged;
        await DetachAsync();
        GC.SuppressFinalize(this);
    }
}
