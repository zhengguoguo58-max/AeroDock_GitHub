using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace GlassDock
{

    public enum AppType
    {
        Exe,

        Shortcut,

        AppX,

        Folder
    }

    public class AppItem : INotifyPropertyChanged
    {
        private string _name = "";
        private string _launchPath = "";
        private string _iconPath = "";
        private AppType _type;

        public event PropertyChangedEventHandler? PropertyChanged;

        // 显示名称
        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                OnPropertyChanged();
            }
        }

        // 启动目标
        // exe路径 / AppUserModelId / 文件夹路径
        public string LaunchPath
        {
            get => _launchPath;
            set
            {
                if (_launchPath == value) return;
                _launchPath = value;
                OnPropertyChanged();
            }
        }

        // 图标缓存路径
        public string IconPath
        {
            get => _iconPath;
            set
            {
                if (_iconPath == value) return;
                _iconPath = value;
                OnPropertyChanged();
            }
        }

        // 应用类型
        public AppType Type
        {
            get => _type;
            set
            {
                if (_type == value) return;
                _type = value;
                OnPropertyChanged();
            }
        }

        public AppItem(
            string name,
            string launchPath,
            AppType type)
        {
            _name = name;
            _launchPath = launchPath;
            _type = type;
            _iconPath = "";
        }

        /// <summary>
        /// 强制通知 WPF MultiBinding 重新拉取最新图标（当外部应用原地更新或快捷方式同步后调用）。
        /// </summary>
        public void NotifyIconRefreshed()
        {
            OnPropertyChanged(nameof(LaunchPath));
            OnPropertyChanged(nameof(IconPath));
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

}
