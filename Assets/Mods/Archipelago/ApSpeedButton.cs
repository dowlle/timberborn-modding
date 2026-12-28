using Timberborn.SingletonSystem;
using Timberborn.TimeSystem;
using Timberborn.UILayoutSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// A separate 30x speed button next to the vanilla speed buttons, shown once the
    /// "Unlock: 30x Speed" item is received. It never touches dev mode.
    ///
    /// ApItem events can arrive on the socket thread, and UI Toolkit must only be
    /// touched on the main thread, so the button state is polled from UpdateSingleton
    /// (as ApShopButton does) instead of changed from the item handler.
    /// </summary>
    internal class ApSpeedButton : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton
    {
        private static readonly Color Normal = new Color32(55, 43, 35, 245);
        private static readonly Color Active = new Color32(242, 188, 74, 255);

        private readonly EventBus _eventBus;
        private readonly UILayout _uiLayout;
        private readonly SpeedManager _speedManager;
        private readonly ArchipelagoSaveData _saveData;

        private Button _button;
        private bool _speedLocked;
        private bool _shownUnlocked;
        private bool _shownEnabled;
        private bool _shownHighlighted;

        public ApSpeedButton(EventBus eventBus, UILayout uiLayout, SpeedManager speedManager,
            ArchipelagoSaveData saveData)
        {
            _eventBus = eventBus;
            _uiLayout = uiLayout;
            _speedManager = speedManager;
            _saveData = saveData;
        }

        public void Load()
        {
            _eventBus.Register(this);
        }

        public void Unload()
        {
            _eventBus.Unregister(this);
            _button?.RemoveFromHierarchy();
            _button = null;
        }

        [OnEvent]
        public void OnShowPrimaryUI(ShowPrimaryUIEvent showPrimaryUIEvent)
        {
            if (_button != null) return;
            _button = new Button(OnClick) { name = "ApSpeed30", text = "30×" };
            _button.style.minWidth = 56;
            _button.style.height = 36;
            _button.style.fontSize = 17;
            _button.style.unityFontStyleAndWeight = FontStyle.Bold;
            _button.style.unityTextAlign = TextAnchor.MiddleCenter;
            _button.style.display = DisplayStyle.None;
            _uiLayout.AddTopRight(_button, 3);
            Refresh(force: true);
        }

        [OnEvent]
        public void OnSpeedLockChanged(SpeedLockChangedEvent speedLockChangedEvent)
        {
            _speedLocked = speedLockChangedEvent.IsLocked;
            Refresh(force: false);
        }

        public void UpdateSingleton()
        {
            Refresh(force: false);
        }

        private void OnClick()
        {
            if (!ApSpeedUnlock.IsEnabled(IsUnlocked(), _speedLocked)) return;
            _speedManager.ChangeSpeed(ApSpeedUnlock.Speed);
        }

        private bool IsUnlocked()
        {
            return _saveData.ReceivedItems.Contains(ApSpeedUnlock.ItemName);
        }

        private void Refresh(bool force)
        {
            if (_button == null) return;
            bool unlocked = IsUnlocked();
            bool enabled = ApSpeedUnlock.IsEnabled(unlocked, _speedLocked);
            bool highlighted = ApSpeedUnlock.IsHighlighted(unlocked, _speedManager.CurrentSpeed);
            if (!force && unlocked == _shownUnlocked && enabled == _shownEnabled
                && highlighted == _shownHighlighted) return;

            _shownUnlocked = unlocked;
            _shownEnabled = enabled;
            _shownHighlighted = highlighted;
            _button.style.display = ApSpeedUnlock.IsVisible(unlocked) ? DisplayStyle.Flex : DisplayStyle.None;
            _button.SetEnabled(enabled);
            _button.style.backgroundColor = highlighted ? Active : Normal;
            _button.style.color = highlighted ? Normal : Active;
            _button.style.opacity = enabled ? 1f : 0.55f;
        }
    }
}
