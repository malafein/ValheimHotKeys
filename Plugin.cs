using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using malafein.Valheim.Shared;
using UnityEngine;

namespace ValheimHotKeys
{
    [BepInPlugin(ModGUID, ModName, ModVersion)]
    public class Plugin : BaseUnityPlugin
    {
        public const string ModGUID = "com.malafein.valheimhotkeys";
        public const string ModName = "Valheim HotKeys";
        public const string ModVersion = "1.4.0";

        public static ConfigEntry<KeyboardShortcut> ToggleHUDConfig;
        public static ConfigEntry<KeyboardShortcut> RepairHammerConfig;
        public static ConfigEntry<KeyboardShortcut>[] HotbarConfigs = new ConfigEntry<KeyboardShortcut>[8];

        private const string ItemBindingsSection = "Custom Item Bindings";
        private const string ItemKeyPrefix = "Item ";
        private const int DefaultItemBindingCount = 8;

        public static List<ConfigEntry<ItemBinding>> CustomItemBindings = new List<ConfigEntry<ItemBinding>>();

        private readonly Harmony harmony = new Harmony(ModGUID);
        private static ConfigEntryBase _waitingEntry;
        private static int _activationFrame = -1;
        private static int _forbiddenFrame = -1;

        // Keybinds has no way to unregister, so each item number is registered once, the first
        // time it's bound, with a getter that reads whatever binding holds that number now.
        private int _registeredItemKeybinds;

        // Add and Remove clicked in Configuration Manager run on the next Update, outside its
        // OnGUI pass, so every IMGUI event of the current frame draws the same rows.
        private Action _pendingItemEdit;

        private void Awake()
        {
            Log.Init(Logger);

            TomlTypeConverter.AddConverter(typeof(ItemBinding), new TypeConverter
            {
                ConvertToObject = (str, type) => ItemBinding.Deserialize(str),
                ConvertToString = (obj, type) => ((ItemBinding)obj).Serialize()
            });

            ToggleHUDConfig = Config.Bind("General", "ToggleHUD", new KeyboardShortcut(KeyCode.F3), "Hotkey to toggle the HUD visibility.");
            RepairHammerConfig = Config.Bind("Actions", "RepairHammer", new KeyboardShortcut(KeyCode.None), "Equips your hammer with repair mode selected. Press again while repairing to put the hammer away.");

            Keybinds.Init(Config);
            Keybinds.Add(ToggleHUDConfig);
            Keybinds.Add(RepairHammerConfig);

            // Valheim's Controls menu gives each hotbar slot one alternate key but can't bind
            // modifiers. Same section and keys as before 1.3.0 removed these, so settings saved
            // back then are picked up again.
            for (int i = 0; i < 8; i++)
            {
                int slotNumber = i + 1;
                var entry = Config.Bind("Hotbar", $"Slot{slotNumber}", new KeyboardShortcut(KeyCode.None), $"Hotkey for hotbar slot {slotNumber}, for shortcuts with modifier keys (e.g. Alt + {slotNumber}). For a single key, use the alternate key in Valheim's own Controls menu.");
                HotbarConfigs[i] = entry;
                Keybinds.Add($"Hotbar slot {slotNumber}", () => entry.Value);
            }

            var orphans = GetOrphanedEntries();
            MigrateSlotKeys(orphans);
            BindItemBindings(orphans);

            Log.Info($"{ModName} {ModVersion} is loading...");
            harmony.PatchAll();
            Log.Info($"{ModName} loaded!");
        }

        private void Update()
        {
            if (_pendingItemEdit == null) return;

            var edit = _pendingItemEdit;
            _pendingItemEdit = null;
            edit();
            RefreshConfigurationManager();
        }

        // BepInEx keeps settings it has no binding for in a private orphan table and loads a
        // key's value from there when it's bound. Null if the table can't be reached.
        private Dictionary<ConfigDefinition, string> GetOrphanedEntries()
        {
            try
            {
                return (Dictionary<ConfigDefinition, string>)AccessTools
                    .Property(typeof(ConfigFile), "OrphanedEntries")
                    .GetValue(Config, null);
            }
            catch (Exception e)
            {
                Log.Warn($"Could not read saved settings that aren't bound yet: {e.Message}");
                return null;
            }
        }

        // Up to 1.3.0 the item bindings were named "Slot 1" to "Slot 8", which read like hotbar
        // slots. Moving each saved value to its new key before binding carries it over. The old
        // key is dropped on the next save.
        private static void MigrateSlotKeys(Dictionary<ConfigDefinition, string> orphans)
        {
            if (orphans == null) return;

            for (int itemNumber = 1; itemNumber <= 8; itemNumber++)
            {
                var oldKey = new ConfigDefinition(ItemBindingsSection, $"Slot {itemNumber}");
                var newKey = new ConfigDefinition(ItemBindingsSection, ItemKeyPrefix + itemNumber);
                if (!orphans.TryGetValue(oldKey, out string value)) continue;

                orphans.Remove(oldKey);
                if (!orphans.ContainsKey(newKey)) orphans[newKey] = value;
            }
        }

        // There is no count setting: the saved "Item N" keys are the record. Item 1 up to the
        // highest saved number is bound, and a cleared binding is still saved (as "Item N =")
        // so it keeps its place. With no saved item binding at all, the defaults are bound.
        private void BindItemBindings(Dictionary<ConfigDefinition, string> orphans)
        {
            var saved = new HashSet<int>();
            if (orphans != null)
            {
                foreach (var key in orphans.Keys)
                {
                    if (key.Section == ItemBindingsSection
                        && key.Key.StartsWith(ItemKeyPrefix)
                        && int.TryParse(key.Key.Substring(ItemKeyPrefix.Length), out int number)
                        && number > 0)
                    {
                        saved.Add(number);
                    }
                }
            }

            bool firstRun = saved.Count == 0;
            int count = firstRun ? DefaultItemBindingCount : saved.Max();

            for (int itemNumber = 1; itemNumber <= count; itemNumber++)
            {
                var entry = BindItemBinding(itemNumber);

                // A gap in hand-edited settings starts empty rather than with Item 1's or 2's default.
                if (!firstRun && !saved.Contains(itemNumber)) entry.Value = new ItemBinding();
            }
        }

        private ConfigEntry<ItemBinding> BindItemBinding(int itemNumber)
        {
            var attributes = new ConfigurationManagerAttributes
            {
                CustomDrawer = DrawItemBindingElement,
                HideDefaultButton = false,
                // Configuration Manager sorts by Order (highest first), then by name, which
                // would put Item 10 before Item 2.
                Order = -itemNumber
            };

            var entry = Config.Bind(
                ItemBindingsSection,
                ItemKeyPrefix + itemNumber,
                DefaultItemBinding(itemNumber),
                new ConfigDescription($"Custom item binding {itemNumber}.", null, attributes));
            CustomItemBindings.Add(entry);

            if (itemNumber > _registeredItemKeybinds)
            {
                int index = itemNumber - 1;
                Keybinds.Add(ItemKeyPrefix + itemNumber, () => ItemShortcut(index));
                _registeredItemKeybinds = itemNumber;
            }

            return entry;
        }

        private static ItemBinding DefaultItemBinding(int itemNumber)
        {
            switch (itemNumber)
            {
                case 1:
                    return new ItemBinding { ItemName = "Healing Mead", Shortcut = new KeyboardShortcut(KeyCode.Mouse3) };
                case 2:
                    return new ItemBinding { ItemName = "Arrow", Shortcut = new KeyboardShortcut(KeyCode.Mouse4) };
                default:
                    return new ItemBinding();
            }
        }

        // A binding with no item name never fires, so its key can't conflict.
        private static KeyboardShortcut ItemShortcut(int index)
        {
            if (index >= CustomItemBindings.Count) return KeyboardShortcut.Empty;

            var binding = CustomItemBindings[index].Value;
            return string.IsNullOrEmpty(binding.ItemName) ? KeyboardShortcut.Empty : binding.Shortcut;
        }

        private void AddItemBinding()
        {
            var entry = BindItemBinding(CustomItemBindings.Count + 1);

            // Item 1 and 2 have defaults for Reset; a newly added row still starts empty.
            entry.Value = new ItemBinding();
        }

        // Moves every later binding up one row and unbinds the last entry, so the item numbers
        // stay contiguous and the last key leaves the file. One binding always stays, so the
        // Add button has a row to sit on and the file never looks like a first run.
        private void RemoveItemBinding(ConfigEntry<ItemBinding> entry)
        {
            int index = CustomItemBindings.IndexOf(entry);
            if (index < 0) return;

            if (CustomItemBindings.Count == 1)
            {
                entry.Value = new ItemBinding();
                return;
            }

            bool saveOnSet = Config.SaveOnConfigSet;
            Config.SaveOnConfigSet = false;
            try
            {
                for (int i = index; i < CustomItemBindings.Count - 1; i++)
                {
                    CustomItemBindings[i].Value = CustomItemBindings[i + 1].Value;
                }

                var last = CustomItemBindings[CustomItemBindings.Count - 1];
                CustomItemBindings.RemoveAt(CustomItemBindings.Count - 1);
                Config.Remove(last.Definition);
            }
            finally
            {
                Config.SaveOnConfigSet = saveOnSet;
            }

            Config.Save();
        }

        // Configuration Manager reads the settings list again each time its window opens; this
        // makes an added or removed row show while it's already open. Both the original
        // BepInEx one and shudnal's Valheim fork have a public BuildSettingList().
        private static void RefreshConfigurationManager()
        {
            try
            {
                foreach (var info in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
                {
                    var instance = info?.Instance;
                    if (instance == null || instance.GetType().Name != "ConfigurationManager") continue;

                    var buildSettingList = AccessTools.Method(instance.GetType(), "BuildSettingList", Type.EmptyTypes);
                    buildSettingList?.Invoke(instance, null);
                }
            }
            catch (Exception e)
            {
                Log.Debug($"Could not refresh Configuration Manager: {e.Message}");
            }
        }

        private void DrawItemBindingElement(ConfigEntryBase entry)
        {
            var bindingEntry = (ConfigEntry<ItemBinding>)entry;
            ItemBinding binding = bindingEntry.Value;

            // -1 for a row Configuration Manager still lists after its binding was removed, until
            // its list is rebuilt.
            int index = CustomItemBindings.IndexOf(bindingEntry);
            bool isLast = index >= 0 && index == CustomItemBindings.Count - 1;

            GUILayout.BeginVertical();
            GUILayout.BeginHorizontal();

            // Item Name field
            string newName = GUILayout.TextField(binding.ItemName, GUILayout.Width(200));
            if (newName != binding.ItemName)
            {
                // IMMUTABLE UPDATE: Create a new object so BepInEx "Reset" recognizes the change
                bindingEntry.Value = new ItemBinding { ItemName = newName, Shortcut = binding.Shortcut };
            }

            GUILayout.Space(10);

            // Shortcut button
            bool isWaiting = _waitingEntry == entry;
            
            GUI.enabled = !isWaiting;
            string shortcutText = isWaiting ? "Press any key..." : Keybinds.Format(binding.Shortcut);
            if (!isWaiting && binding.Shortcut.MainKey == KeyCode.None) shortcutText = "Click to bind";

            if (GUILayout.Button(shortcutText, GUILayout.Width(150)))
            {
                _waitingEntry = entry;
                _activationFrame = Time.frameCount;

                // Clicking a button doesn't take focus from a text field, so a name field
                // typed into just before would otherwise receive the key being bound.
                GUIUtility.keyboardControl = 0;
            }
            GUI.enabled = true;

            if (isWaiting)
            {
                if (GUILayout.Button("Cancel", GUILayout.Width(60)))
                {
                    _waitingEntry = null;
                    _forbiddenFrame = Time.frameCount; // Cooldown for Clear button
                    Event.current.Use();
                }
                else
                {
                    Event e = Event.current;
                    
                    if (Time.frameCount > _activationFrame && (e.type == EventType.KeyDown || e.type == EventType.MouseDown || e.type == EventType.Used))
                    {
                        if (e.type != EventType.Used && (e.type == EventType.MouseUp || e.type == EventType.MouseDrag || e.type == EventType.ScrollWheel))
                        {
                            // Ignore noise
                        }
                        else
                        {
                            KeyCode capturedKey = KeyCode.None;
                            if (e.keyCode != KeyCode.None) capturedKey = e.keyCode;
                            // Valheim 1.0's ZInput only resolves Mouse0-Mouse4, so binding
                            // a higher mouse button would capture a key that never fires.
                            else if (e.button >= 0 && e.button <= 4) capturedKey = (KeyCode)((int)KeyCode.Mouse0 + e.button);

                            // IGNORE Mouse0 (Left Click) to prevent interference with UI buttons
                            if (capturedKey != KeyCode.None && capturedKey != KeyCode.Mouse0)
                            {
                                if (capturedKey == KeyCode.Escape)
                                {
                                    _waitingEntry = null;
                                    e.Use();
                                }
                                else if (capturedKey != KeyCode.LeftControl && capturedKey != KeyCode.RightControl &&
                                         capturedKey != KeyCode.LeftShift && capturedKey != KeyCode.RightShift &&
                                         capturedKey != KeyCode.LeftAlt && capturedKey != KeyCode.RightAlt &&
                                         capturedKey != KeyCode.LeftCommand && capturedKey != KeyCode.RightCommand)
                                {
                                    // Read the physical keys rather than e.control/e.shift/e.alt,
                                    // which can't tell left from right.
                                    KeyCode[] modifiers = Keybinds.HeldModifiers();

                                    // IMMUTABLE UPDATE
                                    bindingEntry.Value = new ItemBinding { ItemName = binding.ItemName, Shortcut = new KeyboardShortcut(capturedKey, modifiers) };
                                    _waitingEntry = null;
                                    e.Use();
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                // Clear button with Forbidden Frame cooldown
                if (GUILayout.Button("Clear", GUILayout.Width(60)))
                {
                    if (Time.frameCount != _forbiddenFrame)
                    {
                        bindingEntry.Value = new ItemBinding { ItemName = "", Shortcut = KeyboardShortcut.Empty };
                        Event.current.Use();
                    }
                }

                GUI.enabled = index >= 0;
                if (GUILayout.Button("Remove", GUILayout.Width(70)))
                {
                    QueueItemEdit(() => RemoveItemBinding(bindingEntry));
                }
                GUI.enabled = true;
            }

            GUILayout.EndHorizontal();

            if (isLast && GUILayout.Button("Add item binding", GUILayout.Width(150)))
            {
                QueueItemEdit(AddItemBinding);
            }

            GUILayout.EndVertical();
        }

        private void QueueItemEdit(Action edit)
        {
            _pendingItemEdit = edit;
            _waitingEntry = null;

            // A focused name field would otherwise keep focus on whichever binding moves into
            // its row.
            GUIUtility.keyboardControl = 0;
            Event.current.Use();
        }

        public class ItemBinding
        {
            public string ItemName = "";
            public KeyboardShortcut Shortcut = KeyboardShortcut.Empty;

            public string Serialize()
            {
                if (string.IsNullOrEmpty(ItemName)) return "";
                return $"{ItemName}|{Shortcut.Serialize()}";
            }

            public static ItemBinding Deserialize(string str)
            {
                var result = new ItemBinding();
                if (string.IsNullOrEmpty(str)) return result;

                int separatorIndex = str.LastIndexOf('|');
                if (separatorIndex == -1)
                {
                    result.ItemName = str;
                    return result;
                }

                result.ItemName = str.Substring(0, separatorIndex);
                string shortcutStr = str.Substring(separatorIndex + 1);
                
                try
                {
                    result.Shortcut = KeyboardShortcut.Deserialize(shortcutStr);
                }
                catch
                {
                    result.Shortcut = KeyboardShortcut.Empty;
                }

                return result;
            }
        }

        // Helper class for Configuration Manager
        public class ConfigurationManagerAttributes
        {
            public System.Action<ConfigEntryBase> CustomDrawer;
            public bool? ShowMultilineText;
            public string DispName;
            public int? Order;
            public bool? HideDefaultButton;
            public bool? HideSettingName;
        }
    }
}
