
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace EAN.ServerManager
{
    public class HandButton : Button
    {
        public HandButton()
        {
            // Use the standard WinUI button appearance.
            DefaultStyleKey = typeof(Button);

            // Change only the mouse cursor.
            Loaded += (sender, args) =>
            {
                ProtectedCursor =
                    InputSystemCursor.Create(
                        InputSystemCursorShape.Hand);
            };
        }
    }
}
