using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using SportRental.Client.Services;
using SportRental.Shared.Services;

namespace SportRental.Client.Layout;

/// <summary>One set of subscriptions per interactive navigation root, including its mobile drawer.</summary>
public abstract class MarketplaceNavigation : ComponentBase, IAsyncDisposable
{
    [Inject] private ICartService Cart { get; set; } = null!;
    [Inject] private IGoodsCart Goods { get; set; } = null!;
    [Inject] private IGoodsApi Offer { get; set; } = null!;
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
    /// <summary>Pozycja „Do kupienia” ma sens dopiero wtedy, gdy któryś sklep coś sprzedaje.</summary>
    protected bool HasGoods { get; private set; }
    protected int CartCount => Cart.GetCart().TotalItems + Goods.Count;

    protected override Task OnInitializedAsync()
    {
        Theme.OnChanged += Refresh;
        Cart.CartChanged += OnCartChanged;
        Goods.Changed += Refresh;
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
        await Goods.LoadAsync();
        if (Disposed)
            return;
        await Theme.InitializeAsync(JS);
        if (Disposed)
            return;
        await OnReadyAsync();
        if (Disposed)
            return;
        StateHasChanged();
        try
        {
            HasGoods = (await Offer.ReadAsync(null, take: 1)).Total > 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException)
        {
            // Menu działa dalej bez tej pozycji.
        }
        if (HasGoods && !Disposed)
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
    protected void OnOverlayKeyDown(KeyboardEventArgs e)
    {
        if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
        {
            DrawerOpen = false;
            UserMenuOpen = false;
        }
    }
    protected Task ToggleThemeAsync() => Theme.ToggleAsync(JS);

    protected async Task LogoutAsync()
    {
        if (LoggingOut || Disposed)
            return;
        LoggingOut = true;
        UserMenuOpen = DrawerOpen = false;
        try
        {
            var loggedOut = await Auth.LogoutAsync();
            if (loggedOut && !Disposed)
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
        Goods.Changed -= Refresh;
        Navigation.LocationChanged -= OnLocationChanged;
        AuthState.AuthenticationStateChanged -= OnAccountChanged;
        await DetachAsync();
        GC.SuppressFinalize(this);
    }
}
