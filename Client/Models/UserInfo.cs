using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Client.Helpers;

namespace Client.Models
{
    public class UserInfo : INotifyPropertyChanged
    {
        public const string DefaultAvatar = "ms-appx:///Assets/utilisateur.png";

        public string ConnectionId { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Avatar { get; set; } = DefaultAvatar;

        /// <summary>Nom du dernier poste sur lequel la personne s'est connectée (envoyé par le serveur).</summary>
        public string MachineName { get; set; } = string.Empty;

        /// <summary>Info-bulle de la liste des utilisateurs : sur quel poste se trouve la personne.</summary>
        public string PresenceToolTip
            => string.IsNullOrWhiteSpace(MachineName) ? RoomsDisplay
                : IsOnline ? $"Poste : {MachineName}"
                : $"Dernier poste : {MachineName}";
        private ObservableCollection<string> _rooms = new();
        private string _colorUserName = string.Empty;
        private string _accentAwareColorUserName = string.Empty;
        private bool _usesAccentContrast;
        private string _status = string.Empty;

        public UserInfo()
        {
            _rooms.CollectionChanged += Rooms_CollectionChanged;
            UpdateAccentAwareColor();
        }

        public ObservableCollection<string> Rooms
        {
            get => _rooms;
            set
            {
                if (_rooms != value)
                {
                    if (_rooms != null)
                        _rooms.CollectionChanged -= Rooms_CollectionChanged;
                    _rooms = value ?? new ObservableCollection<string>();
                    _rooms.CollectionChanged += Rooms_CollectionChanged;
                    OnPropertyChanged(nameof(Rooms));
                    OnPropertyChanged(nameof(RoomsDisplay));
                    IsOnline = _rooms.Count > 0;
                }
            }
        }

        public string ColorUserName
        {
            get => _colorUserName;
            set
            {
                var newValue = value ?? string.Empty;
                if (_colorUserName != newValue)
                {
                    _colorUserName = newValue;
                    OnPropertyChanged(nameof(ColorUserName));
                    UpdateAccentAwareColor();
                }
            }
        }
        public string AccentAwareColorUserName
        {
            get => _accentAwareColorUserName;
            private set
            {
                if (_accentAwareColorUserName != value)
                {
                    _accentAwareColorUserName = value;
                    OnPropertyChanged(nameof(AccentAwareColorUserName));
                }
            }
        }
        public string DisplayName { get; set; } = string.Empty;

        private bool _isOnline;
        public bool IsOnline
        {
            get => _isOnline;
            set
            {
                if (_isOnline != value)
                {
                    _isOnline = value;
                    OnPropertyChanged(nameof(IsOnline));
                }
            }
        }

        public string Status
        {
            get => _status;
            set
            {
                var newValue = value ?? string.Empty;
                if (_status != newValue)
                {
                    _status = newValue;
                    OnPropertyChanged(nameof(Status));
                    OnPropertyChanged(nameof(RoomsDisplay));
                }
            }
        }

        public string Note { get; set; } = string.Empty;

        /// <summary>Indicates that this user belongs to the shared Secrétariat group.</summary>
        public bool IsSecretariat { get; set; }

        /// <summary>
        /// Convenience property returning <see cref="DisplayName"/> if set or
        /// <see cref="Username"/> otherwise.
        /// </summary>
        public string Name => string.IsNullOrWhiteSpace(DisplayName) ? Username : DisplayName;

        /// <summary>Boîte à idées (améliorations, problèmes, remarques) : fil privé avec EyeIdée, gardé un an par le serveur.</summary>
        public const string IdeasUser = "EyeIdée";

        /// <summary>
        /// Returns a comma separated list of rooms the user is connected to.
        /// "A Tous", "Secrétariat" and "EyeIdée" never display the "Hors ligne" label.
        /// </summary>
        public string RoomsDisplay
            => Username == "A Tous" || Username == "Secrétariat" || Username == IdeasUser
                ? string.Join(", ", Rooms)
                : !string.IsNullOrWhiteSpace(Status) ? Status
                : Rooms.Count == 0 ? "Hors ligne" : string.Join(", ", Rooms);

        private void Rooms_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            IsOnline = _rooms.Count > 0;
            OnPropertyChanged(nameof(RoomsDisplay));
        }

        public void RefreshAccentAwareColor()
        {
            UpdateAccentAwareColor();
        }

        public void SetAccentSelection(bool isSelected)
        {
            if (_usesAccentContrast != isSelected)
            {
                _usesAccentContrast = isSelected;
                UpdateAccentAwareColor();
            }
        }

        private void UpdateAccentAwareColor()
        {
            if (string.IsNullOrWhiteSpace(_colorUserName))
            {
                AccentAwareColorUserName = _colorUserName;
                return;
            }

            AppColorSettings colors;
            try { colors = AppSettings.GetObject<AppColorSettings>("Colors") ?? new AppColorSettings(); }
            catch (Exception) { colors = new AppColorSettings(); }

            if (_usesAccentContrast)
            {
                // Ligne sélectionnée : fond de sélection (couleur d'accent). Texte blanc ou noir, toujours lisible.
                var selection = ColorUtils.FromHex(colors.SystemAccentColorDark1);
                AccentAwareColorUserName = ColorUtils.ToHex(ColorUtils.GetContrastingTextColor(selection));
                return;
            }

            // Ligne normale : la couleur de l'utilisateur, foncée ou éclaircie juste assez pour se lire sur le fond.
            var background = ColorUtils.FromHex(colors.AppBackgroundColor);
            var original = ColorUtils.FromHex(_colorUserName);
            AccentAwareColorUserName = ColorUtils.ToHex(ColorUtils.EnsureContrast(original, background, 4.5));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        // Propriétés manquantes pour la correction XLS0432
        public bool CanRenameLocalUser { get; set; }

        public UserInfo Clone()
        {
            var clone = new UserInfo
            {
                ConnectionId = ConnectionId,
                Username = Username,
                DisplayName = DisplayName,
                Avatar = Avatar,
                ColorUserName = ColorUserName,
                Note = Note,
                IsSecretariat = IsSecretariat,
                IsOnline = IsOnline,
                Status = Status,
                MachineName = MachineName,
                CanRenameLocalUser = CanRenameLocalUser
            };

            var roomsToCopy = Rooms?.Where(room => !string.IsNullOrWhiteSpace(room))
                ?? Enumerable.Empty<string>();

            clone.Rooms = new ObservableCollection<string>(roomsToCopy);
            clone.SetAccentSelection(_usesAccentContrast);

            return clone;
        }
    }
}
