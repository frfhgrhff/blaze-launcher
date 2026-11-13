using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Quartzcraft.Core;

/// <summary>最小化的 MVVM 基础设施（不依赖源生成器，便于在任意环境编译）。</summary>
public abstract class ObservableObject : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChangedAll() => PropertyChanged?.Invoke(this, new(""));
}
