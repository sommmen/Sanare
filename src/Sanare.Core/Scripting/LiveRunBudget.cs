namespace Sanare.Core.Scripting;

// Counts the live loads an authoring call asks for: a submit, a capture or a first draft each cost one, with the reference-page and alternate-input checks a submit runs included in it.
internal sealed class LiveRunBudget(int maximum)
{
    private int _used;

    public bool TryCharge() => Interlocked.Increment(ref _used) <= maximum;
}
