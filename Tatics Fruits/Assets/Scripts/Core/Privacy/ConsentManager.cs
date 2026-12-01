using System;
using System.Collections.Generic;
using Core.SaveSystem;
using Gameplay.Utils;
using GoogleMobileAds.Ump.Api;
using UnityEngine;

namespace Core.Privacy
{
    /// <summary>
    /// Ordem de privacidade do app:
    ///   1. Termos/LGPD aceitos (LgpdView)
    ///   2. Formulário de consentimento do Google (UMP) — aparece só onde a lei exige (EEE/Reino Unido/etc.)
    ///   3. Pedido de rastreamento do iOS (ATT), se ainda não decidido E o jogador não recusou no passo 2.
    ///      A Apple (diretriz 5.1.1(iv)) rejeita o app se o ATT aparece depois de um "não" no formulário.
    ///   4. Libera anúncios, analytics e push
    ///
    /// Quem depende disso usa <see cref="WhenResolved"/> em vez de inicializar no Start.
    /// O objeto é criado sozinho na primeira cena; não precisa estar em nenhuma cena.
    /// </summary>
    public class ConsentManager : MonoBehaviour
    {
        private static ConsentManager _instance;
        private static readonly List<Action> PendingCallbacks = new();
        private static readonly Queue<Action> MainThreadQueue = new();

        private bool _flowStarted;

        /// <summary>Fluxo terminou (com ou sem erro). Antes disso nada de anúncio, analytics ou push.</summary>
        public static bool IsResolved { get; private set; }

        /// <summary>O SDK do AdMob pode ser inicializado e anúncios podem ser pedidos.</summary>
        public static bool CanRequestAds { get; private set; }

        /// <summary>
        /// Unity Analytics / Firebase Analytics podem coletar.
        /// Conservador: em regiões onde o UMP exige consentimento, fica desligado,
        /// porque o formulário do Google não cobre esses SDKs.
        /// </summary>
        public static bool CanCollectAnalytics { get; private set; }

        /// <summary>Usuário aceitou os termos; push pode ser pedido.</summary>
        public static bool CanAskForNotifications { get; private set; }

        /// <summary>
        /// Rastreamento para anúncios liberado: o jogador não recusou no formulário do Google
        /// e, no iOS, permitiu no ATT. Sem isso, nada de sinais de anúncio no Firebase.
        /// </summary>
        public static bool CanTrack { get; private set; }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>Só em build de desenvolvimento: simula usuário no EEE para testar o formulário.</summary>
        public static bool DebugForceEea = false;

        /// <summary>Só em build de desenvolvimento: IDs de teste (aparecem no logcat/Xcode na primeira execução).</summary>
        public static readonly List<string> DebugTestDeviceHashedIds = new();
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (_instance != null) return;
            var go = new GameObject("[ConsentManager]");
            _instance = go.AddComponent<ConsentManager>();
            DontDestroyOnLoad(go);
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void Start()
        {
            if (HasAcceptedTerms())
                BeginFlow();
        }

        private void Update()
        {
            lock (MainThreadQueue)
            {
                while (MainThreadQueue.Count > 0)
                    MainThreadQueue.Dequeue()?.Invoke();
            }
        }

        // -----------------------------------------------------------------
        // API pública
        // -----------------------------------------------------------------

        /// <summary>Executa agora se já resolvido; senão, quando o fluxo terminar. Sempre na thread principal.</summary>
        public static void WhenResolved(Action action)
        {
            if (action == null) return;

            if (IsResolved)
            {
                action();
                return;
            }

            PendingCallbacks.Add(action);
        }

        /// <summary>Chamado pela tela de termos (LGPD) quando o jogador aceita.</summary>
        public static void NotifyTermsAccepted()
        {
            if (_instance == null) Bootstrap();
            _instance.BeginFlow();
        }

        /// <summary>
        /// O UMP exige um ponto de acesso para o jogador rever a escolha quando
        /// ele está numa região regulada. Use para mostrar/esconder o botão nas Configurações.
        /// </summary>
        public static bool IsPrivacyOptionsRequired
        {
            get
            {
#if UNITY_EDITOR
                return false;
#else
                return ConsentInformation.PrivacyOptionsRequirementStatus == PrivacyOptionsRequirementStatus.Required;
#endif
            }
        }

        public static void ShowPrivacyOptions(Action onClosed = null)
        {
#if UNITY_EDITOR
            onClosed?.Invoke();
#else
            ConsentForm.ShowPrivacyOptionsForm(error =>
            {
                RunOnMainThread(() =>
                {
                    if (error != null)
                        Debug.LogWarning($"[ConsentManager] Falha ao abrir opções de privacidade: {error.Message}");

                    RefreshFlags();
                    onClosed?.Invoke();
                });
            });
#endif
        }

        /// <summary>Usado na exclusão de conta: esquece consentimentos para o próximo início.</summary>
        public static void ResetAll()
        {
#if !UNITY_EDITOR
            ConsentInformation.Reset();
#endif
            IsResolved = false;
            CanRequestAds = false;
            CanCollectAnalytics = false;
            CanAskForNotifications = false;
            CanTrack = false;
            PendingCallbacks.Clear();
            if (_instance != null) _instance._flowStarted = false;
        }

        // -----------------------------------------------------------------
        // Fluxo
        // -----------------------------------------------------------------

        private static bool HasAcceptedTerms()
        {
            var profile = SaveManager.Instance.Load<PlayerProfileData>();
            return profile != null && profile.hasAcceptedLGPD;
        }

        private void BeginFlow()
        {
            if (_flowStarted) return;
            _flowStarted = true;

#if UNITY_EDITOR
            // O UMP não roda de verdade no Editor.
            Finish(editorFallback: true);
#else
            var request = new ConsentRequestParameters
            {
                TagForUnderAgeOfConsent = false,
#if DEVELOPMENT_BUILD
                ConsentDebugSettings = new ConsentDebugSettings
                {
                    DebugGeography = DebugForceEea ? DebugGeography.EEA : DebugGeography.Disabled,
                    TestDeviceHashedIds = DebugTestDeviceHashedIds
                }
#endif
            };

            ConsentInformation.Update(request, updateError =>
            {
                RunOnMainThread(() =>
                {
                    if (updateError != null)
                    {
                        // Sem rede, por exemplo. Segue com o que já estava salvo do último uso,
                        // mas não pede o ATT: sem saber se o jogador está numa região que exige
                        // o formulário, ele poderia aparecer antes da escolha. Tenta de novo no próximo início.
                        Debug.LogWarning($"[ConsentManager] Falha ao atualizar consentimento: {updateError.Message}");
                        Finish(editorFallback: false);
                        return;
                    }

                    ConsentForm.LoadAndShowConsentFormIfRequired(formError =>
                    {
                        RunOnMainThread(() =>
                        {
                            if (formError != null)
                                Debug.LogWarning($"[ConsentManager] Falha no formulário de consentimento: {formError.Message}");

                            RequestTrackingThenFinish();
                        });
                    });
                });
            });
#endif
        }

        private void RequestTrackingThenFinish()
        {
            if (!ConsentFormAllowsTracking())
            {
                // O jogador recusou (ou ainda não respondeu) o formulário do Google.
                // Não mostra o ATT: perguntar de novo depois de um "não" viola a diretriz 5.1.1(iv).
                Debug.Log("[ConsentManager] Formulário recusado; ATT não será pedido.");
                Finish(editorFallback: false);
                return;
            }

            // Se a mensagem de IDFA estiver configurada no AdMob, o UMP já mostrou o ATT
            // e aqui ele volta direto. Caso contrário, pedimos nós mesmos.
            TrackingAuthorization.RequestIfNeeded(_ => RunOnMainThread(() => Finish(editorFallback: false)));
        }

        /// <summary>
        /// A escolha no formulário do Google permite rastreamento?
        /// Onde o GDPR não se aplica, não há formulário e a decisão fica com o ATT.
        /// Onde se aplica, exige consentimento nos propósitos do TCF 1 (guardar/acessar dados no aparelho),
        /// 3 (criar perfil de anúncios personalizados) e 4 (usar esse perfil para escolher anúncios).
        /// </summary>
        private static bool ConsentFormAllowsTracking()
        {
#if UNITY_EDITOR
            return true;
#else
            // Região regulada e o formulário ainda não foi respondido (não carregou, por exemplo).
            if (ConsentInformation.ConsentStatus == ConsentStatus.Required)
                return false;

            if (TrackingAuthorization.ReadConsentValue("IABTCF_gdprApplies") != "1")
                return true;

            var purposes = TrackingAuthorization.ReadConsentValue("IABTCF_PurposeConsents") ?? string.Empty;
            return HasPurposeConsent(purposes, 1) && HasPurposeConsent(purposes, 3) && HasPurposeConsent(purposes, 4);
#endif
        }

        /// <summary>IABTCF_PurposeConsents é uma sequência de '0'/'1'; a posição 0 é o propósito 1.</summary>
        private static bool HasPurposeConsent(string purposes, int purpose)
        {
            var index = purpose - 1;
            return index >= 0 && index < purposes.Length && purposes[index] == '1';
        }

        private static void Finish(bool editorFallback)
        {
            if (editorFallback)
            {
                CanRequestAds = true;
                CanCollectAnalytics = true;
                CanAskForNotifications = true;
                CanTrack = true;
            }
            else
            {
                RefreshFlags();
            }

            IsResolved = true;
            Debug.Log($"[ConsentManager] Resolvido. Ads={CanRequestAds} Analytics={CanCollectAnalytics} Push={CanAskForNotifications} Track={CanTrack}");

            var callbacks = PendingCallbacks.ToArray();
            PendingCallbacks.Clear();
            foreach (var cb in callbacks)
            {
                try { cb(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        private static void RefreshFlags()
        {
#if UNITY_EDITOR
            CanRequestAds = true;
            CanCollectAnalytics = true;
#else
            CanRequestAds = ConsentInformation.CanRequestAds();

            var status = ConsentInformation.ConsentStatus;
            var regulatedRegion = status == ConsentStatus.Required || status == ConsentStatus.Obtained;
            CanCollectAnalytics = !regulatedRegion;
#endif
            CanAskForNotifications = true;

            // No Android, TrackingAuthorization.Current sempre responde Authorized (ATT não existe).
            CanTrack = CanRequestAds
                       && ConsentFormAllowsTracking()
                       && TrackingAuthorization.Current == TrackingAuthorization.Status.Authorized;
        }

        private static void RunOnMainThread(Action action)
        {
            lock (MainThreadQueue)
                MainThreadQueue.Enqueue(action);
        }
    }
}
