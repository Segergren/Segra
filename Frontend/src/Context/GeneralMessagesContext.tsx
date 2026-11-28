import { createContext, ReactNode, useEffect, useRef, useState } from 'react';
import {
  isShowModalMessage,
  isStorageWarningMessage,
  isRecoveryPromptMessage,
  ModalMessage,
  StorageWarningMessage,
  RecoveryPromptMessage,
} from '../Models/WebSocketMessages';
import { useModal } from './ModalContext';
import GenericModal from '../Components/GenericModal';
import ConfirmationModal from '../Components/ConfirmationModal';
import RecoveryModal from '../Components/RecoveryModal';
import DiscordPresencePromptModal from '../Components/DiscordPresencePromptModal';
import WumpusOverlay from '../Components/Settings/WumpusOverlay';
import { useSettings, useSettingsUpdater } from './SettingsContext';
import { useAppState } from './AppStateContext';
import { sendMessageToBackend } from '../Utils/MessageUtils';

const GeneralMessagesContext = createContext<undefined>(undefined);

export function GeneralMessagesProvider({ children }: { children: ReactNode }) {
  const { openModal, closeModal, isModalOpen } = useModal();
  // Backend modals that arrive while another modal is open are shown one at a time.
  const pendingModals = useRef<ModalMessage[]>([]);
  const modalOpenRef = useRef(false);
  const settings = useSettings();
  const updateSettings = useSettingsUpdater();
  const { platform } = useAppState();
  const presencePromptShown = useRef(false);
  const [wumpusRun, setWumpusRun] = useState<number | null>(null);

  useEffect(() => {
    modalOpenRef.current = isModalOpen;
    if (!isModalOpen && pendingModals.current.length > 0) {
      openGenericModal(pendingModals.current.shift()!);
    }
  }, [isModalOpen]);

  // Asked once per window after an update. Closed without an answer, it returns the next time the window opens.
  // Shown 2 s after startup, after any modal that is open by then
  useEffect(() => {
    if (!settings.discordRichPresencePromptPending || presencePromptShown.current) return;

    const timer = setTimeout(() => {
      presencePromptShown.current = true;
      modalOpenRef.current = true;

      const answer = (enable: boolean) => {
        updateSettings(
          { discordRichPresence: enable, discordRichPresencePromptPending: false },
          true,
        );
        sendMessageToBackend('AnswerDiscordPresencePrompt', { enable });
        closeModal();
        // WebKitGTK does not reliably keep the alpha channel of a WebM
        if (enable && platform !== 'linux') setWumpusRun((run) => (run ?? 0) + 1);
      };
      openModal(<DiscordPresencePromptModal onAnswer={answer} />, { size: 'lg' });
    }, 2000);
    return () => clearTimeout(timer);
  }, [settings.discordRichPresencePromptPending]);

  useEffect(() => {
    const handleWebSocketMessage = (event: CustomEvent<any>) => {
      const message = event.detail;

      if (isShowModalMessage(message)) {
        if (modalOpenRef.current) {
          pendingModals.current.push(message.content);
        } else {
          openGenericModal(message.content);
        }
      }

      if (isStorageWarningMessage(message)) {
        openStorageWarningModal(message.content);
      }

      if (isRecoveryPromptMessage(message)) {
        openRecoveryPromptModal(message.content);
      }
    };

    window.addEventListener('websocket-message', handleWebSocketMessage as EventListener);

    return () => {
      window.removeEventListener('websocket-message', handleWebSocketMessage as EventListener);
    };
  }, []);

  const openGenericModal = (modalData: ModalMessage) => {
    // Set before the re-render so a second message in the same burst queues instead of replacing this one.
    modalOpenRef.current = true;
    openModal(
      <GenericModal
        title={modalData.title}
        subtitle={modalData.subtitle}
        description={modalData.description}
        type={modalData.type}
        onClose={closeModal}
      />,
    );
  };

  const openStorageWarningModal = (warningData: StorageWarningMessage) => {
    let responded = false;
    const respond = (confirmed: boolean) => {
      if (responded) return;
      responded = true;
      sendMessageToBackend('StorageWarningConfirm', {
        warningId: warningData.warningId,
        confirmed,
        action: warningData.action,
        actionData: warningData.actionData,
      });
    };

    openModal(
      <ConfirmationModal
        title={warningData.title}
        description={warningData.description}
        confirmText={warningData.confirmText}
        cancelText={warningData.cancelText}
        onConfirm={() => {
          respond(true);
          closeModal();
        }}
        onCancel={() => {
          respond(false);
          closeModal();
        }}
      />,
      { onDismiss: () => respond(false) },
    );
  };

  const openRecoveryPromptModal = (recoveryData: RecoveryPromptMessage) => {
    openModal(<RecoveryModal files={recoveryData.files} onClose={closeModal} />);
  };

  return (
    <GeneralMessagesContext.Provider value={undefined}>
      {children}
      {wumpusRun !== null && <WumpusOverlay key={wumpusRun} onDone={() => setWumpusRun(null)} />}
    </GeneralMessagesContext.Provider>
  );
}
