using Microsoft.JSInterop;

namespace SportRental.Client.Services;

/// <summary>
/// Zarządza motywem jasnym/ciemnym po stronie widoku klienta, synchronizując stan
/// z kluczem localStorage["rs-theme-dark"] oraz funkcją window.rsApplyTheme w App.razor.
/// </summary>
public sealed class ClientThemeService
{
    public const string StorageKey = "rs-theme-dark";

    private bool _initialized;

    public bool IsDarkMode { get; private set; }

    public event Action? OnChanged;

    public async Task InitializeAsync(IJSRuntime js)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            var saved = await js.InvokeAsync<string?>("localStorage.getItem", StorageKey);
            var dark = string.Equals(saved, "1", StringComparison.Ordinal);
            await ApplyInternalAsync(js, dark, persist: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSDisconnectedException or JSException or OperationCanceledException)
        {
            // Prerender, rozłączony obwód, zablokowany localStorage lub środowisko testowe bez skonfigurowanego JSInterop.
            _initialized = false;
        }
    }

    public Task ToggleAsync(IJSRuntime js) => SetDarkModeAsync(js, !IsDarkMode);

    public Task SetDarkModeAsync(IJSRuntime js, bool dark) => ApplyInternalAsync(js, dark, persist: true);

    private async Task ApplyInternalAsync(IJSRuntime js, bool dark, bool persist)
    {
        var changed = IsDarkMode != dark;
        IsDarkMode = dark;
        _initialized = true;

        try
        {
            if (persist)
            {
                await js.InvokeVoidAsync("localStorage.setItem", StorageKey, dark ? "1" : "0");
            }

            await js.InvokeVoidAsync("window.rsApplyTheme", dark);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSDisconnectedException or JSException or OperationCanceledException)
        {
            // Bezpieczne wyciszenie w prerenderze, przy rozłączeniu obwodu lub w testach komponentowych.
        }

        if (changed || persist)
        {
            OnChanged?.Invoke();
        }
    }
}
