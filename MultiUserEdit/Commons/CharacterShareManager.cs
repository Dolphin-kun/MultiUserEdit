using MultiUserEdit.Commons.EventHandlers;
using MultiUserEdit.Commons.Events;
using MultiUserEdit.Networking;
using MultiUserEdit.ViewModels;
using MultiUserEdit.Views;
using Microsoft.Win32;
using Newtonsoft.Json;
using System.IO;
using System.Windows;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal class CharacterShareManager(
        SessionClient sessionClient,
        FileTransferManager fileTransferManager,
        Func<Guid> getLocalUserId,
        Func<Guid, string> getUserName,
        Func<MultiUserEditViewModel?> getViewModel,
        Action<Action> executeRemoteAction,
        Func<Window?> getOwnerWindow,
        Func<string, bool> isAwaited)
    {
        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan FileWaitTimeout = TimeSpan.FromMinutes(2);

        private readonly HashSet<string> requested = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> newNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Action>> waiting = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CharacterSharedEvent> received = new(StringComparer.Ordinal);
        private readonly HashSet<string> deciding = new(StringComparer.Ordinal);
        private readonly Queue<CharacterSharedEvent> questions = new();
        private bool asking;

        private static bool IsDecided(string characterName) =>
            !string.IsNullOrEmpty(characterName) && CharacterResolver.TryGetMapping(characterName, out _);

        public bool DecideFromProject(string characterName)
        {
            if (IsDecided(characterName)) return true;
            if (FindUsedCharacter(characterName) is not { } used) return false;

            bool isWaiting;
            lock (waiting) isWaiting = waiting.ContainsKey(characterName);
            if (isWaiting) Decide(characterName, used.Name);
            else CharacterResolver.SetMapping(characterName, used.Name);
            return true;
        }

        public void RequestIfNeeded(string characterName, Guid ownerId)
        {
            if (string.IsNullOrEmpty(characterName) || IsDecided(characterName)) return;

            lock (requested)
            {
                if (!requested.Add(characterName)) return;
            }

            var evt = new CharacterRequestEvent(characterName, getLocalUserId())
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = getLocalUserId()
            };
            _ = sessionClient.SendAsync(ownerId.ToString(), evt);

            ScheduleReplyTimeout(characterName);
        }

        private void ScheduleReplyTimeout(string characterName)
        {
            _ = Task.Delay(ReplyTimeout).ContinueWith(_ =>
            {
                lock (received)
                {
                    if (received.ContainsKey(characterName) || deciding.Contains(characterName)) return;
                }
                if (IsDecided(characterName)) return;

                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (IsDecided(characterName)) return;
                    if (!isAwaited(characterName))
                    {
                        Drop(characterName);
                        return;
                    }
                    Decide(characterName, characterName);
                });
            }, TaskScheduler.Default);
        }

        public void WhenDecided(string characterName, Action action)
        {
            lock (waiting)
            {
                if (!waiting.TryGetValue(characterName, out var actions))
                {
                    actions = [];
                    waiting[characterName] = actions;
                }
                actions.Add(action);
            }
        }

        public void Reset()
        {
            lock (requested) requested.Clear();
            lock (waiting) waiting.Clear();
            lock (received)
            {
                received.Clear();
                foreach (var question in questions) deciding.Remove(question.CharacterName);
                questions.Clear();
            }
            CharacterResolver.ClearMappings();
        }

        private async Task SendCharacterFilesAsync(CharacterRequestEvent evt, IReadOnlyList<SharedFile> files)
        {
            foreach (var file in await fileTransferManager.ConfirmCharacterSendAsync(evt.CharacterName, files))
            {
                _ = fileTransferManager.SendDirectAsync(file, evt.RequesterId, sessionClient, getLocalUserId());
            }
        }

        public void HandleRequest(CharacterRequestEvent evt)
        {
            var character = FindUsedCharacter(evt.CharacterName);

            string characterJson = string.Empty;
            IReadOnlyList<SharedFile> files = [];

            if (character != null)
            {
                try
                {
                    (characterJson, files) = MediaFileResolver.SerializeCharacterForSync(character);
                }
                catch
                {
                    characterJson = string.Empty;
                }
            }

            if (evt.IncludeFiles)
            {
                _ = SendCharacterFilesAsync(evt, files);
                return;
            }

            var sharedEvt = new CharacterSharedEvent(evt.CharacterName, characterJson, [.. files.Select(file => file.Name)])
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = getLocalUserId()
            };
            _ = sessionClient.SendAsync(evt.RequesterId.ToString(), sharedEvt);
        }

        private Character? FindUsedCharacter(string sharedName) =>
            getViewModel()?.Scenes?.Timelines
                .SelectMany(timeline => timeline.Items)
                .Where(item => CharacterResolver.GetSharedName(item) == sharedName)
                .Select(CharacterResolver.GetCharacter)
                .FirstOrDefault();

        public void HandleShared(CharacterSharedEvent evt)
        {
            if (IsDecided(evt.CharacterName)) return;

            lock (received)
            {
                received[evt.CharacterName] = evt;
                if (!deciding.Add(evt.CharacterName)) return;

                questions.Enqueue(evt);
                if (asking) return;
                asking = true;
            }

            Application.Current?.Dispatcher.InvokeAsync(AskQuestions);
        }

        private void AskQuestions()
        {
            try
            {
                while (true)
                {
                    CharacterSharedEvent evt;
                    lock (received)
                    {
                        if (!questions.TryDequeue(out var next)) return;
                        evt = next;
                    }

                    if (isAwaited(evt.CharacterName)) Ask(evt);
                    else Drop(evt.CharacterName);
                }
            }
            finally
            {
                lock (received) asking = false;
            }
        }

        private void Ask(CharacterSharedEvent evt)
        {
            var ownerName = getUserName(evt.ExecutorId);
            var characters = CharacterResolver.GetLocalCharacters();

            var canCreate = !string.IsNullOrEmpty(evt.CharacterJson);

            var dialog = new CharacterImportDialog(evt.CharacterName, ownerName, characters, canCreate)
            {
                Owner = getOwnerWindow()
            };

            if (dialog.ShowDialog() == true && dialog.LinkedCharacter == null && canCreate)
            {
                if (TryAskNewName(evt.CharacterName, characters, out var newName))
                {
                    newNames[evt.CharacterName] = newName;
                    CreateCharacter(evt);
                    return;
                }
            }

            var linked = dialog.LinkedCharacter ?? characters.FirstOrDefault(c => c.Name == evt.CharacterName);
            Decide(evt.CharacterName, linked?.Name ?? evt.CharacterName);
        }

        private void SynthesizeWaitingVoices(string remoteName)
        {
            try
            {
                var timelines = getViewModel()?.Scenes?.Timelines;
                if (timelines == null) return;

                foreach (var item in timelines.SelectMany(timeline => timeline.Items))
                {
                    if (item is not VoiceItem voice) continue;
                    if (!string.Equals(voice.CharacterName, remoteName, StringComparison.Ordinal)) continue;

                    CharacterResolver.TryResolveCharacter(voice);
                    if (voice.Character == null) continue;

                    VoiceSynthesizer.Request(voice);
                }
            }
            catch
            {
            }
        }

        private static void ApplyCustomVoiceDirectory(Character character, string sharedName)
        {
            if (!character.CustomVoiceIsEnabled) return;
            if (!string.IsNullOrEmpty(character.CustomVoiceDirectory)) return;

            if (CustomVoiceDirectoryStore.Get(sharedName) is { } remembered)
            {
                character.CustomVoiceDirectory = remembered;
                return;
            }

            var chosen = AskForCustomVoiceDirectory(character.Name);
            if (string.IsNullOrEmpty(chosen)) return;

            character.CustomVoiceDirectory = chosen;
            CustomVoiceDirectoryStore.Set(sharedName, chosen);
        }

        private static string? AskForCustomVoiceDirectory(string characterName)
        {
            var answer = MessageBoxHelper.Show(
                string.Format(Texts.CustomVoiceAsk, characterName),
                Texts.CustomVoiceTitle,
                MessageBoxButton.YesNo);

            if (answer != MessageBoxResult.Yes) return null;

            try
            {
                var dialog = new OpenFolderDialog
                {
                    Title = string.Format(Texts.SelectVoiceFolder, characterName)
                };

                return dialog.ShowDialog() == true ? dialog.FolderName : null;
            }
            catch
            {
                return null;
            }
        }

        private bool TryAskNewName(string suggestedName, IReadOnlyList<Character> characters, out string newName)
        {
            var existingNames = characters.Select(c => c.Name).ToList();

            var dialog = new CharacterNameDialog(GetUniqueName(suggestedName, existingNames), existingNames)
            {
                Owner = getOwnerWindow()
            };

            if (dialog.ShowDialog() == true && dialog.CharacterName.Length > 0)
            {
                newName = dialog.CharacterName;
                return true;
            }

            newName = string.Empty;
            return false;
        }

        private void CreateCharacter(CharacterSharedEvent evt)
        {
            var missingFiles = MediaFileResolver.GetMissingFileNames(evt.MediaFileNames);
            if (missingFiles.Count == 0)
            {
                CreateCharacterCore(evt);
                return;
            }

            var request = new CharacterRequestEvent(evt.CharacterName, getLocalUserId(), IncludeFiles: true)
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = getLocalUserId()
            };
            _ = sessionClient.SendAsync(evt.ExecutorId.ToString(), request);

            var viewModel = getViewModel();
            if (viewModel == null)
            {
                CreateCharacterCore(evt);
                return;
            }

            TransferWaiter.WhenFilesReady(viewModel, missingFiles, () => CreateCharacterCore(evt), FileWaitTimeout);
        }

        private static void NotifyMissingCharacterFiles(string characterName, IReadOnlyList<string> missingFiles)
        {
            foreach (var name in missingFiles)
            {
                ErrorNotifier.NotifyList(
                    Texts.TachieNotReceivedTitle,
                    string.Format(Texts.TachieNotReceivedLead, characterName),
                    ErrorNotifier.Quote(Path.GetFileName(TachieFileResolver.ToLocalSeparators(name))),
                    Texts.TachieNotReceivedNote);
            }
        }

        private void CreateCharacterCore(CharacterSharedEvent evt)
        {
            string? failure = null;

            try
            {
                var sharedRoot = TachieFileResolver.GetSharedRoot(evt.CharacterName);
                Directory.CreateDirectory(sharedRoot);

                var stillMissing = MediaFileResolver.GetMissingFileNames(evt.MediaFileNames);
                if (stillMissing.Count > 0) NotifyMissingCharacterFiles(evt.CharacterName, stillMissing);

                var characterJson = MediaFileResolver.ResolveCharacterJson(evt.CharacterJson, evt.MediaFileNames, sharedRoot);
                var character = JsonConvert.DeserializeObject<Character>(characterJson, ItemSerializerOptions.Character);

                var characters = CharacterSettingsAccessor.GetCharacters();

                if (character == null)
                {
                    failure = Texts.CharacterSettingsUnreadable;
                }
                else if (characters == null)
                {
                    failure = string.Format(Texts.CharacterListUnavailable, CharacterSettingsAccessor.UnavailableReason);
                }
                else
                {
                    newNames.Remove(evt.CharacterName, out var requestedName);
                    character.Name = GetUniqueName(
                        string.IsNullOrWhiteSpace(requestedName) ? evt.CharacterName : requestedName,
                        characters.Select(c => c.Name));

                    ApplyCustomVoiceDirectory(character, evt.CharacterName);

                    characters.Add(character);
                    CharacterSettingsAccessor.Save();

                    Decide(evt.CharacterName, character.Name);
                    return;
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not create a shared character", ex);
                failure = ex.Message;
            }

            MessageBoxHelper.Show(
                string.Format(Texts.CharacterAddFailed, evt.CharacterName, failure),
                Texts.CharacterImport,
                MessageBoxButton.OK);

            Decide(evt.CharacterName, evt.CharacterName);
        }

        private static string GetUniqueName(string baseName, IEnumerable<string> existingNames)
        {
            var names = existingNames.ToHashSet(StringComparer.Ordinal);
            if (!names.Contains(baseName)) return baseName;

            for (var index = 2; ; index++)
            {
                var candidate = $"{baseName} ({index})";
                if (!names.Contains(candidate)) return candidate;
            }
        }

        private void Drop(string characterName)
        {
            lock (requested) requested.Remove(characterName);
            lock (waiting) waiting.Remove(characterName);
            lock (received)
            {
                received.Remove(characterName);
                deciding.Remove(characterName);
            }
        }

        private void Decide(string remoteName, string localName)
        {
            CharacterResolver.SetMapping(remoteName, localName);

            List<Action>? actions;
            lock (waiting)
            {
                waiting.Remove(remoteName, out actions);
            }
            lock (received)
            {
                received.Remove(remoteName);
                deciding.Remove(remoteName);
            }

            SynthesizeWaitingVoices(remoteName);

            if (actions == null) return;

            foreach (var action in actions)
            {
                executeRemoteAction(action);
            }
        }
    }
}
