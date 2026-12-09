using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using ChatClient.Shared.Models;

namespace ChatClient.Shared.ViewModels
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private string _statusText = "Готов к поиску";
        private string _findButtonText = "Найти собеседника";
        private bool _isChatVisible;
        private bool _isCallPanelVisible;
        private bool _isCallIdle = true;
        private bool _isCallActive;
        private bool _isIncomingCallVisible;
        private bool _isInputEnabled;
        private bool _isFindEnabled;
        private double _callPanelHeight;
        private string _directLinkToolTip = string.Empty;
        private bool _showDirectLinkStatus;
        private string _myVoiceStatus = string.Empty;
        private bool _isMyVoiceStatusVisible;
        private double _myGlowOpacity;
        private double _peerGlowOpacity;
        private string _peerVoiceStatusText = "В голосовом чате";
        private string _peerVoiceStatusColor = "#949BA4";
        private string _incomingCallSubtitle = "Входящий голосовой звонок…";
        private bool _incomingAcceptEnabled = true;
        private string _incomingAcceptToolTip = "Принять";
        private bool _isVideoOverlayVisible;
        private bool _showLocalVideoInCall;
        private bool _showRemoteVideoInCall;
        private bool _isMicrophoneMuted;
        private bool _isVideoCameraOn;
        private string _peerVolumeHeader = "Громкость: 100%";
        private string _peerMuteButtonText = "Заглушить собеседника";
        private bool _isPeerMuted;
        private float _peerVolumePercent = 100f;

        public ObservableCollection<MessageModel> Messages { get; } = new ObservableCollection<MessageModel>();

        public string StatusText
        {
            get => _statusText;
            set { _statusText = value; OnPropertyChanged(nameof(StatusText)); }
        }

        public string FindButtonText
        {
            get => _findButtonText;
            set { _findButtonText = value; OnPropertyChanged(nameof(FindButtonText)); }
        }

        public bool IsChatVisible
        {
            get => _isChatVisible;
            set { _isChatVisible = value; OnPropertyChanged(nameof(IsChatVisible)); }
        }

        public bool IsCallPanelVisible
        {
            get => _isCallPanelVisible;
            set { _isCallPanelVisible = value; OnPropertyChanged(nameof(IsCallPanelVisible)); }
        }

        public bool IsCallIdle
        {
            get => _isCallIdle;
            set { _isCallIdle = value; OnPropertyChanged(nameof(IsCallIdle)); }
        }

        public bool IsCallActive
        {
            get => _isCallActive;
            set { _isCallActive = value; OnPropertyChanged(nameof(IsCallActive)); }
        }

        public bool IsIncomingCallVisible
        {
            get => _isIncomingCallVisible;
            set { _isIncomingCallVisible = value; OnPropertyChanged(nameof(IsIncomingCallVisible)); }
        }

        public bool IsInputEnabled
        {
            get => _isInputEnabled;
            set { _isInputEnabled = value; OnPropertyChanged(nameof(IsInputEnabled)); }
        }

        public bool IsFindEnabled
        {
            get => _isFindEnabled;
            set { _isFindEnabled = value; OnPropertyChanged(nameof(IsFindEnabled)); }
        }

        public double CallPanelHeight
        {
            get => _callPanelHeight;
            set { _callPanelHeight = value; OnPropertyChanged(nameof(CallPanelHeight)); }
        }

        public string DirectLinkToolTip
        {
            get => _directLinkToolTip;
            set { _directLinkToolTip = value ?? string.Empty; OnPropertyChanged(nameof(DirectLinkToolTip)); }
        }

        public bool ShowDirectLinkStatus
        {
            get => _showDirectLinkStatus;
            set { _showDirectLinkStatus = value; OnPropertyChanged(nameof(ShowDirectLinkStatus)); }
        }

        public string MyVoiceStatus
        {
            get => _myVoiceStatus;
            set { _myVoiceStatus = value ?? string.Empty; OnPropertyChanged(nameof(MyVoiceStatus)); }
        }

        public bool IsMyVoiceStatusVisible
        {
            get => _isMyVoiceStatusVisible;
            set { _isMyVoiceStatusVisible = value; OnPropertyChanged(nameof(IsMyVoiceStatusVisible)); }
        }

        public double MyGlowOpacity
        {
            get => _myGlowOpacity;
            set { _myGlowOpacity = value; OnPropertyChanged(nameof(MyGlowOpacity)); }
        }

        public double PeerGlowOpacity
        {
            get => _peerGlowOpacity;
            set { _peerGlowOpacity = value; OnPropertyChanged(nameof(PeerGlowOpacity)); }
        }

        public string PeerVoiceStatusText
        {
            get => _peerVoiceStatusText;
            set { _peerVoiceStatusText = value ?? string.Empty; OnPropertyChanged(nameof(PeerVoiceStatusText)); }
        }

        public string PeerVoiceStatusColor
        {
            get => _peerVoiceStatusColor;
            set { _peerVoiceStatusColor = value ?? "#949BA4"; OnPropertyChanged(nameof(PeerVoiceStatusColor)); }
        }

        public string IncomingCallSubtitle
        {
            get => _incomingCallSubtitle;
            set { _incomingCallSubtitle = value ?? string.Empty; OnPropertyChanged(nameof(IncomingCallSubtitle)); }
        }

        public bool IncomingAcceptEnabled
        {
            get => _incomingAcceptEnabled;
            set { _incomingAcceptEnabled = value; OnPropertyChanged(nameof(IncomingAcceptEnabled)); }
        }

        public string IncomingAcceptToolTip
        {
            get => _incomingAcceptToolTip;
            set { _incomingAcceptToolTip = value ?? string.Empty; OnPropertyChanged(nameof(IncomingAcceptToolTip)); }
        }

        public bool IsVideoOverlayVisible
        {
            get => _isVideoOverlayVisible;
            set { _isVideoOverlayVisible = value; OnPropertyChanged(nameof(IsVideoOverlayVisible)); }
        }

        public bool ShowLocalVideoInCall
        {
            get => _showLocalVideoInCall;
            set { _showLocalVideoInCall = value; OnPropertyChanged(nameof(ShowLocalVideoInCall)); }
        }

        public bool ShowRemoteVideoInCall
        {
            get => _showRemoteVideoInCall;
            set { _showRemoteVideoInCall = value; OnPropertyChanged(nameof(ShowRemoteVideoInCall)); }
        }

        public bool IsMicrophoneMuted
        {
            get => _isMicrophoneMuted;
            set { _isMicrophoneMuted = value; OnPropertyChanged(nameof(IsMicrophoneMuted)); }
        }

        public bool IsVideoCameraOn
        {
            get => _isVideoCameraOn;
            set { _isVideoCameraOn = value; OnPropertyChanged(nameof(IsVideoCameraOn)); }
        }

        public string PeerVolumeHeader
        {
            get => _peerVolumeHeader;
            set { _peerVolumeHeader = value ?? string.Empty; OnPropertyChanged(nameof(PeerVolumeHeader)); }
        }

        public string PeerMuteButtonText
        {
            get => _peerMuteButtonText;
            set { _peerMuteButtonText = value ?? string.Empty; OnPropertyChanged(nameof(PeerMuteButtonText)); }
        }

        public bool IsPeerMuted
        {
            get => _isPeerMuted;
            set { _isPeerMuted = value; OnPropertyChanged(nameof(IsPeerMuted)); }
        }

        public float PeerVolumePercent
        {
            get => _peerVolumePercent;
            set
            {
                _peerVolumePercent = value;
                OnPropertyChanged(nameof(PeerVolumePercent));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public void ResetToIdle()
        {
            StatusText = "Готов к поиску";
            FindButtonText = "Найти собеседника";
            IsChatVisible = false;
            IsCallPanelVisible = false;
            IsInputEnabled = false;
            IsIncomingCallVisible = false;
            ShowIdleCall();
            ClearDirectLinkStatus();
            Messages.Clear();
        }

        public void ShowSearching()
        {
            StatusText = "Ищем собеседника…";
            FindButtonText = "Отменить поиск";
        }

        public void ShowConnected()
        {
            StatusText = "Собеседник на связи";
            FindButtonText = "Отключиться";
            IsChatVisible = true;
            IsCallPanelVisible = false;
            IsInputEnabled = true;
            ShowIdleCall();
        }

        public void ShowPeerLeft()
        {
            StatusText = "Собеседник отключился";
            IsInputEnabled = false;
            IsCallPanelVisible = false;
            IsIncomingCallVisible = false;
            ShowIdleCall();
            ClearDirectLinkStatus();
        }

        public void ShowProtocolFailed()
        {
            StatusText = "Не удалось установить защищённый канал";
            FindButtonText = "Найти собеседника";
            IsChatVisible = false;
            IsCallPanelVisible = false;
            IsInputEnabled = false;
            IsIncomingCallVisible = false;
            ShowIdleCall();
            ClearDirectLinkStatus();
            Messages.Clear();
        }

        public void ShowIdleCall()
        {
            IsCallIdle = true;
            IsCallActive = false;
            IsCallPanelVisible = false;
            CallPanelHeight = 0;
            IsVideoOverlayVisible = false;
            ShowLocalVideoInCall = false;
            ShowRemoteVideoInCall = false;
            IsMicrophoneMuted = false;
            IsVideoCameraOn = false;
            MyGlowOpacity = 0;
            PeerGlowOpacity = 0;
            IsMyVoiceStatusVisible = false;
            MyVoiceStatus = string.Empty;
            PeerVoiceStatusText = "В голосовом чате";
            PeerVoiceStatusColor = "#949BA4";
        }

        public void ShowActiveCall()
        {
            IsCallIdle = false;
            IsCallActive = true;
            IsCallPanelVisible = true;
            CallPanelHeight = 0;
        }

        public void AddSystemMessage(string text)
        {
            Messages.Add(new MessageModel
            {
                Text = text,
                Timestamp = DateTime.Now,
                IsOwnMessage = false,
                Type = MessageType.System,
                Status = MessageStatus.Sent
            });
        }

        public MessageModel AddChatMessage(string text, bool isOwn, MessageStatus status)
        {
            var message = new MessageModel
            {
                Text = text,
                Timestamp = DateTime.Now,
                IsOwnMessage = isOwn,
                Type = MessageType.Normal,
                Status = status
            };
            Messages.Add(message);
            return message;
        }

        public void SetDirectLinkStatus(string toolTip, bool visible = true)
        {
            DirectLinkToolTip = toolTip ?? string.Empty;
            ShowDirectLinkStatus = visible && DirectLinkToolTip.Length > 0;
        }

        public void ClearDirectLinkStatus()
        {
            DirectLinkToolTip = string.Empty;
            ShowDirectLinkStatus = false;
        }

        public void UpdatePeerVolumeUi(float volume, bool muted)
        {
            PeerVolumePercent = volume;
            PeerVolumeHeader = muted
                ? "Собеседник заглушен"
                : $"Громкость: {volume:F0}%";
            PeerMuteButtonText = muted ? "Включить звук собеседника" : "Заглушить собеседника";
        }

        protected void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}