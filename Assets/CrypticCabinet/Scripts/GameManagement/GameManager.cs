// Copyright (c) Meta Platforms, Inc. and affiliates.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using CrypticCabinet.Passthrough;
using CrypticCabinet.Photon;
using CrypticCabinet.SceneManagement;
using CrypticCabinet.UI;
using Fusion;
using Meta.Utilities;
using Meta.XR.MRUtilityKit;
using Meta.XR.Samples;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CrypticCabinet.GameManagement
{
    /// <summary>
    ///     This class manages the game phases dynamically.
    ///     This is a singleton for convenience, so that from any part of the game anything can request
    ///     to proceed to the next phase of the gameplay if desired.
    /// </summary>
    [MetaCodeSample("CrypticCabinet")]
    public class GameManager : Singleton<GameManager>
    {
        /// <summary>
        ///     Represents the current game phase of the gameplay.
        /// </summary>
        [SerializeField] private GamePhase m_currentGamePhase;

        /// <summary>
        ///     Represents the full list of game phases of the gameplay.
        /// </summary>
        [SerializeField] private List<GamePhase> m_listOfGamePhases;
        [SerializeField] private GameObject m_sceneUnderstanding;
        [SerializeField] private SceneUnderstandingLocationPlacer m_objectPlacer;
        [SerializeField] private PassthroughConfigurator m_passthroughConfiguratorPrefab;

        /// <summary>
        ///     How many times the room is requested from the device before giving up.
        /// </summary>
        private const int SCENE_LOAD_ATTEMPTS = 3;

        private int m_currentGamePhaseIndex;
        private bool m_gameplayStarted;
        private Coroutine m_waitForSceneUnderstandingCoroutine;

        public bool GameWasRestarted;
        public Action OnGamePhaseChanged;

        /// <summary>
        /// Performed on Awake to ensure that the initial configuration is valid.
        /// </summary>
        protected override void InternalAwake()
        {
            // Ensure we have a definition for the gameplay phases
            Debug.Assert(m_listOfGamePhases != null, nameof(m_listOfGamePhases) + " != null");
            Debug.Assert(m_listOfGamePhases.Count > 0, nameof(m_listOfGamePhases) + " count > 0");

            // No game phase is initially performed. To start the gameplay we call StartGameplay().
            m_currentGamePhaseIndex = -1;
            m_objectPlacer.OnSceneLoadingFailed += OnSceneLoadingFailed;
        }

        /// <summary>
        /// Remove any callback when the object is destroyed.
        /// </summary>
        protected override void OnDestroy()
        {
            if (m_objectPlacer != null)
            {
                m_objectPlacer.OnSceneLoadingFailed -= OnSceneLoadingFailed;
            }

            base.OnDestroy();
        }

        /// <summary>
        ///     Starts the gameplay by initializing the current game phase and running it.
        /// </summary>
        public void StartGameplay()
        {
            if (m_currentGamePhaseIndex != -1 && m_currentGamePhase != null)
            {
                // The gameplay already started, nothing to do.
                return;
            }

            UISystem.Instance.ShowMessage("Analyzing the room.\nPlease wait...", null, -1);
            m_sceneUnderstanding.SetActive(true);
            _ = LoadSceneFromDevice();
            
            if (m_waitForSceneUnderstandingCoroutine != null)
            {
                StopCoroutine(m_waitForSceneUnderstandingCoroutine);
            }
            m_waitForSceneUnderstandingCoroutine = StartCoroutine(nameof(WaitForSceneUnderstanding));
            m_objectPlacer.gameObject.SetActive(true);

            if (PassthroughChanger.Instance == null && m_passthroughConfiguratorPrefab)
            {
                _ = PhotonConnector.Instance.Runner.Spawn(m_passthroughConfiguratorPrefab);
            }
        }

        /// <summary>
        ///     Restart the flow for the entire gameplay.
        ///     Call this function if you need to re-initialize the game management to the initial state.
        /// </summary>
        public void RestartGameplay()
        {
            SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
        }

        /// <summary>
        ///     Jumps to the next gameplay phase.
        ///     If no more phases are available, the end of gameplay is reached and nothing happens.
        /// </summary>
        public void NextGameplayPhase()
        {
            if (!IsLastGameplayPhase())
            {
                GoToGameplayPhase(m_currentGamePhaseIndex + 1);
            }
            else
            {
                m_currentGamePhase = null;
                Log.Debug("End of gameplay reached");
            }
        }

        /// <summary>
        ///     Returns the current game phase of the gameplay.
        /// </summary>
        /// <returns>The current game phase, or null if the gameplay was not started yet.</returns>
        public GamePhase GetCurrentGamePhase()
        {
            return m_currentGamePhase;
        }

        /// <summary>
        /// Wait for all the scene understanding to complete before starting the first game phase.
        /// </summary>
        /// <returns>Waits for scene understanding to complete.</returns>
        private IEnumerator WaitForSceneUnderstanding()
        {
            yield return new WaitUntil(() => m_objectPlacer.HasLoadingCompleted());
            yield return null;

            if (m_gameplayStarted)
            {
                Log.Error("StartGameplay called, but we already started the game.");
                yield break;
            }

            NextGameplayPhase();
        }

        /// <summary>
        ///     Loads the room from the device. MR Utility Kit fails the scene discovery if it can't start or if it
        ///     stalls, so on the master client (single player or host) failed attempts are retried before falling
        ///     back to <see cref="OnSceneLoadingFailed"/>. Guests already use the room shared by the host, so a failed
        ///     local load is only logged, as before.
        /// </summary>
        private async Task LoadSceneFromDevice()
        {
            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    var result = await MRUK.Instance.LoadSceneFromDevice();

                    // DiscoveryOngoing: another load is running and raises SceneLoadedEvent when it completes.
                    if (this == null || result is MRUK.LoadDeviceResult.Success or MRUK.LoadDeviceResult.DiscoveryOngoing)
                    {
                        return;
                    }

                    var connector = PhotonConnector.Instance;
                    if (connector == null || connector.Runner == null || !connector.IsMasterClient())
                    {
                        Debug.LogWarning($"[GameManager] Loading the local room failed: {result}");
                        return;
                    }

                    var canRetry = result is not (MRUK.LoadDeviceResult.NoScenePermission
                        or MRUK.LoadDeviceResult.FailurePermissionInsufficient
                        or MRUK.LoadDeviceResult.NoRoomsFound
                        or MRUK.LoadDeviceResult.NotInitialized);
                    if (!canRetry || attempt >= SCENE_LOAD_ATTEMPTS)
                    {
                        Debug.LogError($"[GameManager] Loading the room failed after {attempt} attempt(s): {result}");
                        OnSceneLoadingFailed();
                        return;
                    }

                    Debug.LogWarning($"[GameManager] Loading the room failed ({result}), retrying.");
                    await Task.Delay(1000);
                    if (this == null)
                    {
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        /// <summary>
        /// Callback when the Scene fails too load. We cancel the coroutine for scene understanding, show an error
        /// message and restart the game.
        /// </summary>
        private void OnSceneLoadingFailed()
        {
            if (m_waitForSceneUnderstandingCoroutine != null)
            {
                StopCoroutine(m_waitForSceneUnderstandingCoroutine);
                m_waitForSceneUnderstandingCoroutine = null;
            }

            UISystem.Instance.ShowMessage("No room found.\nReturning to main menu...", ShutdownAndRestartGameplay, 3);
        }

        /// <summary>
        ///     Shuts down the Photon session before reloading the scene, as the other ways back to the main menu do.
        /// </summary>
        private async void ShutdownAndRestartGameplay()
        {
            try
            {
                if (PhotonConnector.Instance != null)
                {
                    await PhotonConnector.Instance.Shutdown();
                }
            }
            finally
            {
                RestartGameplay();
            }
        }

        /// <summary>
        ///     True if the current game phase is the last on the gameplay.
        /// </summary>
        /// <returns>True if we are in the last gameplay phase.</returns>
        private bool IsLastGameplayPhase() =>
            m_currentGamePhase != null && m_listOfGamePhases.Count > 0 &&
            m_currentGamePhase == m_listOfGamePhases[^1];

        /// <summary>
        ///     Jumps to the desired gameplay phase by index.
        ///     If the index is invalid, nothing happens.
        /// </summary>
        private void GoToGameplayPhase(int gamePhaseIndex)
        {
            if (gamePhaseIndex > m_listOfGamePhases.Count)
            {
                Log.Error("Index of requested game phase does not exist!");
                return;
            }

            // Deinitialize current phase before jumping to the next one
            if (m_currentGamePhase != null)
            {
                m_currentGamePhase.Deinitialize();
            }

            m_currentGamePhaseIndex = gamePhaseIndex;
            m_currentGamePhase = m_listOfGamePhases[m_currentGamePhaseIndex];
            OnGamePhaseChanged?.Invoke();
            InitializeCurrentGameplayPhase();
        }

        /// <summary>
        ///     Initializes the current gameplay phase, if not initialized yet.
        /// </summary>
        private void InitializeCurrentGameplayPhase()
        {
            if (m_currentGamePhase != null)
            {
                m_currentGamePhase.Initialize();
            }
            else
            {
                Debug.LogError("Current game phase was not set, initialize failed!");
            }
        }
    }
}