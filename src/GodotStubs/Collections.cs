namespace Godot.Collections;

// Godot Array<T> wrapper
public class Array<T> : List<T>
{
    public Array() { }
    public Array(IEnumerable<T> items) : base(items) { }

    // Real Godot returns IEnumerator<T> here; List<T> returns its own struct
    // enumerator, so the inherited member does not match the signature the game's
    // IL asks for and the call fails with "Method not found". That also makes any
    // method whose body contains such a foreach unpatchable by Harmony, which is
    // how NEventLayout.RemoveNodesOnPortrait stayed broken after being patched.
    public new IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();
}

// Godot Dictionary
public class Dictionary<TKey, TValue> : System.Collections.Generic.Dictionary<TKey, TValue>
    where TKey : notnull
{
    public Dictionary() { }
}

// Non-generic Array
public class Array : List<Variant>
{
    public Array() { }
    public new IEnumerator<Variant> GetEnumerator() => ((IEnumerable<Variant>)this).GetEnumerator();
}

// Non-generic Dictionary: Variant -> Variant in real Godot. Its absence made the
// *generic* Dictionary<string, float> in NAudioManager.PlayOneShot's signature
// unresolvable ("Could not load type 'Godot.Collections.Dictionary'").
public class Dictionary : System.Collections.Generic.Dictionary<Variant, Variant>
{
    public Dictionary() { }
}
