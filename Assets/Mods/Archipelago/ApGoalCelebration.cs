using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Timberborn.CameraSystem;
using Timberborn.EntitySystem;
using Timberborn.FireworkSystem;
using Timberborn.GameSound;
using Timberborn.QuickNotificationSystem;
using Timberborn.SingletonSystem;
using UnityEngine;
using Random = UnityEngine.Random;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Marks the moment the Archipelago goal is sent: the wonder congratulation sound,
    /// a notification, and a volley of the game's own fireworks launched around the
    /// camera focus. Copies what the game's internal FireworkSpawner does, so no
    /// Firework Launcher or Fireworks goods are needed. Everything is best effort:
    /// the goal is sent before this runs, and a failure only logs.
    /// </summary>
    public class ApGoalCelebration : ILoadableSingleton, IUpdatableSingleton
    {
        private const int Volley = 12;
        private const float MinInterval = 0.2f;
        private const float MaxInterval = 0.4f;
        private const float Spread = 6f;
        private const string FireworkTypeName = "Timberborn.FireworkSystem.Firework";

        private readonly EntityService _entityService;
        private readonly FireworkSpecService _fireworkSpecs;
        private readonly CameraService _cameraService;
        private readonly GameUISoundController _uiSound;
        private readonly QuickNotificationService _notifications;

        private List<string> _burstIds;
        private MethodInfo _getFirework;
        private MethodInfo _launch;
        private int _pending;
        private float _nextLaunch;

        public ApGoalCelebration(
            EntityService entityService,
            FireworkSpecService fireworkSpecs,
            CameraService cameraService,
            GameUISoundController uiSound,
            QuickNotificationService notifications)
        {
            _entityService = entityService;
            _fireworkSpecs = fireworkSpecs;
            _cameraService = cameraService;
            _uiSound = uiSound;
            _notifications = notifications;
        }

        public void Load()
        {
            // Firework is internal; reach GetComponent<Firework>() and Launch through
            // reflection, like ApEffectHandler does for other game components.
            try
            {
                var fireworkType = typeof(FireworkSpec).Assembly.GetType(FireworkTypeName);
                _launch = fireworkType?.GetMethod("Launch",
                    new[] { typeof(Vector3), typeof(Quaternion), typeof(float) });
                _getFirework = typeof(EntityComponent).GetMethods()
                    .FirstOrDefault(m => m.Name == "GetComponent" && m.IsGenericMethodDefinition
                                         && m.GetParameters().Length == 0)
                    ?.MakeGenericMethod(fireworkType);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Archipelago] Goal fireworks unavailable: {ex.Message}");
            }
            if (_launch == null || _getFirework == null)
                Debug.LogWarning("[Archipelago] Goal fireworks unavailable: Firework.Launch not found");
        }

        /// <summary>Called once when the goal is sent.</summary>
        public void Celebrate()
        {
            try { _uiSound.PlayWonderCongratulationSound(); }
            catch (Exception ex) { Debug.LogWarning($"[Archipelago] Goal sound failed: {ex.Message}"); }

            try { _notifications.SendNotification("Archipelago goal complete!"); }
            catch (Exception ex) { Debug.LogWarning($"[Archipelago] Goal notification failed: {ex.Message}"); }

            _pending = Volley;
            _nextLaunch = Time.unscaledTime;
            Debug.Log("[Archipelago] Goal celebration started.");
        }

        public void UpdateSingleton()
        {
            if (_pending <= 0 || Time.unscaledTime < _nextLaunch) return;
            _pending--;
            _nextLaunch = Time.unscaledTime + Random.Range(MinInterval, MaxInterval);
            try
            {
                LaunchOne();
            }
            catch (Exception ex)
            {
                _pending = 0;
                Debug.LogWarning($"[Archipelago] Goal fireworks stopped: {ex}");
            }
        }

        private void LaunchOne()
        {
            if (_launch == null || _getFirework == null)
            {
                _pending = 0;
                return;
            }

            _burstIds ??= _fireworkSpecs.GetFireworkIds()
                .Where(id => _fireworkSpecs.GetFireworkSpec(id).HasBurst)
                .ToList();
            if (_burstIds.Count == 0)
            {
                _pending = 0;
                return;
            }

            var spec = _fireworkSpecs.GetFireworkSpec(_burstIds[Random.Range(0, _burstIds.Count)]);
            var entity = _entityService.Instantiate(spec.Blueprint);
            entity.GameObject.SetActive(true);
            var firework = _getFirework.Invoke(entity, null);
            var position = _cameraService.Target
                           + new Vector3(Random.Range(-Spread, Spread), 0.5f, Random.Range(-Spread, Spread));
            // Straight up is Euler(-90, yaw, 0), as in FireworkLauncherModel.
            var rotation = Quaternion.Euler(-90f + Random.Range(-20f, 20f), Random.Range(-180f, 180f), 0f);
            _launch.Invoke(firework, new object[] { position, rotation, Random.Range(20f, 35f) });
        }
    }
}
