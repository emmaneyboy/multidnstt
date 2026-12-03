using System.ComponentModel;
using System.Windows;
using MultiDnstt.App.ViewModels;

namespace MultiDnstt.App.Views;

public partial class ConfigurationView
{
    public ConfigurationView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ConfigurationViewModel previous)
            {
                PropertyChangedEventManager.RemoveHandler(previous, OnSshEditorChanged, nameof(ConfigurationViewModel.SshEditor));
            }

            if (e.NewValue is ConfigurationViewModel current)
            {
                PropertyChangedEventManager.AddHandler(current, OnSshEditorChanged, nameof(ConfigurationViewModel.SshEditor));
            }

            ClearInputs();
        };
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ConfigurationViewModel viewModel)
        {
            viewModel.PasswordInput = PasswordInput.Password;
            viewModel.KeyPassphraseInput = PassphraseInput.Password;
        }
    }

    private void OnSshEditorChanged(object? sender, PropertyChangedEventArgs e) => ClearInputs();

    private void ClearInputs()
    {
        PasswordInput.Clear();
        PassphraseInput.Clear();
    }
}
