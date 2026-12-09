using System;
using System.ComponentModel;

namespace ChatClient.Shared.Models
{
    public enum MessageType
    {
        Normal,
        System
    }

    public enum MessageStatus
    {
        Sent,
        Delivered,
        Read
    }

    public class MessageModel : INotifyPropertyChanged
    {
        private string _text;
        private bool _isOwnMessage;
        private MessageStatus _status = MessageStatus.Sent;
        private MessageType _type = MessageType.Normal;

        public string Id { get; set; } = Guid.NewGuid().ToString();

        public string Text
        {
            get => _text;
            set
            {
                _text = value;
                OnPropertyChanged(nameof(Text));
            }
        }

        public DateTime Timestamp { get; set; }

        public bool IsOwnMessage
        {
            get => _isOwnMessage;
            set
            {
                _isOwnMessage = value;
                OnPropertyChanged(nameof(IsOwnMessage));
            }
        }

        public MessageType Type
        {
            get => _type;
            set
            {
                _type = value;
                OnPropertyChanged(nameof(Type));
                OnPropertyChanged(nameof(IsSystemMessage));
            }
        }

        public bool IsSystemMessage => Type == MessageType.System;

        public MessageStatus Status
        {
            get => _status;
            set
            {
                _status = value;
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusIcon));
                OnPropertyChanged(nameof(StatusColorHex));
            }
        }

        public string Time => Timestamp.ToString("HH:mm");

        public string StatusIcon
        {
            get
            {
                switch (Status)
                {
                    case MessageStatus.Sent:
                        return "✓";
                    case MessageStatus.Delivered:
                    case MessageStatus.Read:
                        return "✓✓";
                    default:
                        return "✓";
                }
            }
        }

        public string StatusColorHex =>
            Status == MessageStatus.Read ? "#0096FF" : "#969696";

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}