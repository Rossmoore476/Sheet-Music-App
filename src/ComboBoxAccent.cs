using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sheet_Music_App
{
    /// <summary>
    /// Shows a ComboBox in the accent colour, as an accent button is (a project page's Open project), or as it normally
    /// is. ComboBox has no accent style of its own, so its colours (AccentComboBoxResources.xaml) go in its resources,
    /// where its template looks them up, and its template is applied again so that it does. (Not while its list is open:
    /// then once it has closed.)
    /// </summary>
    internal static class ComboBoxAccent
    {
        private static readonly Uri ResourcesUri = new("ms-appx:///AccentComboBoxResources.xaml");

        private sealed class State
        {
            // Its accent colours, while it shows them.
            public ResourceDictionary? Resources;
            // Whether it should show them (once its list has closed).
            public bool Wanted;
            public bool Waiting;
        }

        private static readonly ConditionalWeakTable<ComboBox, State> States = new();

        public static void Set(ComboBox box, bool accent)
        {
            var state = States.GetOrCreateValue(box);
            state.Wanted = accent;
            if (!box.IsDropDownOpen)
            {
                Apply(box, state);
            }
            else if (!state.Waiting)
            {
                state.Waiting = true;
                box.DropDownClosed += DropDownClosed;
            }
        }

        private static void DropDownClosed(object? sender, object e)
        {
            if (sender is not ComboBox box || !States.TryGetValue(box, out var state)) return;
            box.DropDownClosed -= DropDownClosed;
            state.Waiting = false;
            // (After it has finished closing.)
            box.DispatcherQueue.TryEnqueue(() => Apply(box, state));
        }

        private static void Apply(ComboBox box, State state)
        {
            if ((state.Resources != null) == state.Wanted) return;
            if (state.Wanted)
            {
                state.Resources = new ResourceDictionary { Source = ResourcesUri };
                box.Resources.MergedDictionaries.Add(state.Resources);
                box.Style = (Style)state.Resources["AccentComboBoxStyle"];
            }
            else
            {
                box.Resources.MergedDictionaries.Remove(state.Resources);
                state.Resources = null;
                box.ClearValue(FrameworkElement.StyleProperty);
            }

            // Its template again, which looks up the colours in its resources as it's applied.
            box.Template = null;
            box.ClearValue(Control.TemplateProperty);
        }
    }
}
