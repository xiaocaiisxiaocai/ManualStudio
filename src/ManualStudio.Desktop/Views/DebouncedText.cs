using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Threading;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// Attached two-way text binding for search boxes: delays pushing UI keystrokes to the ViewModel so fast typing does not
/// re-query SQLite on every character, while programmatic ViewModel updates, clearing the box, Enter, or losing focus
/// synchronize immediately.
/// </summary>
public static class DebouncedText
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(180);
    private static readonly ConditionalWeakTable<TextBox, State> States = new();

    // Default value must be null (not "") so an initial TwoWay binding to "" transitions null -> "" and hooks the box.
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<TextBox, string?>(
            "Text", typeof(DebouncedText), defaultValue: null, defaultBindingMode: BindingMode.TwoWay);

    static DebouncedText()
    {
        TextProperty.Changed.AddClassHandler<TextBox>(OnBoundTextChanged);
        // Second line of defense: even if a ViewModel starts at null, typing into any TextBox bound to DebouncedText.Text
        // hooks the control immediately so search never goes dead.
        TextBox.TextProperty.Changed.AddClassHandler<TextBox>(OnAnyTextBoxTextChanged);
    }

    public static string? GetText(TextBox box) => box.GetValue(TextProperty);
    public static void SetText(TextBox box, string? value) => box.SetValue(TextProperty, value);

    private static void OnBoundTextChanged(TextBox box, AvaloniaPropertyChangedEventArgs e)
    {
        var state = EnsureHooked(box);
        if (state.Pushing)
            return;
        state.Timer.Stop();
        var next = e.GetNewValue<string?>() ?? "";
        if ((box.Text ?? "") != next)
        {
            state.Pulling = true;
            try { box.Text = next; }
            finally { state.Pulling = false; }
        }
    }

    private static void OnAnyTextBoxTextChanged(TextBox box, AvaloniaPropertyChangedEventArgs e)
    {
        if (!box.IsSet(TextProperty))
            return;
        EnsureHooked(box).OnControlTextChanged();
    }

    private static State EnsureHooked(TextBox box)
    {
        if (States.TryGetValue(box, out var existing))
            return existing;
        var state = new State(box);
        States.Add(box, state);
        box.LostFocus += (_, _) => state.Flush();
        box.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
                state.Flush();
        };
        box.DetachedFromVisualTree += (_, _) =>
        {
            if (state.Timer.IsEnabled)
                state.Flush();
            else
                state.Timer.Stop();
        };
        return state;
    }

    private sealed class State
    {
        private readonly TextBox _box;
        public DispatcherTimer Timer { get; }
        public bool Pulling { get; set; }
        public bool Pushing { get; private set; }

        public State(TextBox box)
        {
            _box = box;
            Timer = new DispatcherTimer { Interval = Delay };
            Timer.Tick += (_, _) => Flush();
        }

        public void OnControlTextChanged()
        {
            if (Pulling)
                return;
            if (string.IsNullOrEmpty(_box.Text))
            {
                Flush();
                return;
            }
            Timer.Stop();
            Timer.Start();
        }

        public void Flush()
        {
            Timer.Stop();
            var value = _box.Text ?? "";
            if ((GetText(_box) ?? "") == value)
                return;
            Pushing = true;
            try { SetText(_box, value); }
            finally { Pushing = false; }
        }
    }
}
