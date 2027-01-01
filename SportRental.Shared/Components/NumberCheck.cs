using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace SportRental.Shared.Components;

/// <summary>Pole z liczbą, której nie da się odczytać.</summary>
internal interface ICheckedNumber
{
    /// <summary>Co poprawić albo null, gdy liczba jest czytelna.</summary>
    string? Wrong { get; }
}

/// <summary>
/// Pilnuje pól liczbowych w środku. Pole z błędnym wpisem trzyma starą wartość, więc przed zapisem
/// trzeba sprawdzić <see cref="Problem"/>. Inaczej zapisałaby się inna liczba niż ta na ekranie.
/// </summary>
public sealed class NumberCheck : ComponentBase
{
    private readonly List<ICheckedNumber> _fields = [];

    [Parameter] public RenderFragment? ChildContent { get; set; }

    public string? Problem => _fields.Select(number => number.Wrong).FirstOrDefault(wrong => wrong is not null);

    internal void Add(ICheckedNumber field) => _fields.Add(field);
    internal void Remove(ICheckedNumber field) => _fields.Remove(field);

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<CascadingValue<NumberCheck>>(0);
        builder.AddComponentParameter(1, nameof(CascadingValue<NumberCheck>.Value), this);
        builder.AddComponentParameter(2, nameof(CascadingValue<NumberCheck>.IsFixed), true);
        builder.AddComponentParameter(3, nameof(CascadingValue<NumberCheck>.ChildContent), ChildContent);
        builder.CloseComponent();
    }
}
