using System.Collections.Generic;
using Timberborn.BottomBarSystem;
using Timberborn.SingletonSystem;
using Timberborn.ToolButtonSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Provides the AP Shop button for the bottom bar, with a small dot in its corner
    /// showing the connection state (#36): green connected, red not connected.
    /// ArchipelagoManager has no reconnecting state (a closed socket just sets
    /// IsConnected to false), so there is no third color.
    ///
    /// OnConnectionChanged can fire on the socket thread (OnSocketClosed), and UI
    /// Toolkit must only be touched on the main thread, so the dot polls IsConnected
    /// from UpdateSingleton instead of subscribing to the event.
    /// </summary>
    internal class ApShopButton : IBottomBarElementsProvider, IUpdatableSingleton
    {
        private const float DotSize = 10f;
        private static readonly Color ConnectedColor = new Color(90f / 255f, 190f / 255f, 90f / 255f);
        private static readonly Color DisconnectedColor = new Color(200f / 255f, 70f / 255f, 60f / 255f);

        private static readonly string ToolImageKey = "ApShopTool";
        private readonly ApShopTool _apShopTool;
        private readonly ToolButtonFactory _toolButtonFactory;
        private VisualElement _dot;
        private bool _dotConnected;

        public ApShopButton(ApShopTool apShopTool, ToolButtonFactory toolButtonFactory)
        {
            _apShopTool = apShopTool;
            _toolButtonFactory = toolButtonFactory;
        }

        public IEnumerable<BottomBarElement> GetElements()
        {
            var button = _toolButtonFactory.CreateGrouplessRed(_apShopTool, ToolImageKey);
            _dot = CreateDot();
            button.Root.Add(_dot);
            _dotConnected = ArchipelagoManager.IsConnected;
            ApplyDotColor();
            yield return BottomBarElement.CreateSingleLevel(button.Root);
        }

        public void UpdateSingleton()
        {
            if (_dot == null) return;
            var connected = ArchipelagoManager.IsConnected;
            if (connected == _dotConnected) return;
            _dotConnected = connected;
            ApplyDotColor();
        }

        private static VisualElement CreateDot()
        {
            var dot = new VisualElement { name = "ApConnectionDot", pickingMode = PickingMode.Ignore };
            var style = dot.style;
            style.position = Position.Absolute;
            style.top = 2;
            style.right = 2;
            style.width = DotSize;
            style.height = DotSize;
            style.borderTopLeftRadius = DotSize / 2;
            style.borderTopRightRadius = DotSize / 2;
            style.borderBottomLeftRadius = DotSize / 2;
            style.borderBottomRightRadius = DotSize / 2;
            return dot;
        }

        private void ApplyDotColor()
        {
            _dot.style.backgroundColor = new StyleColor(_dotConnected ? ConnectedColor : DisconnectedColor);
        }
    }
}
