using System.ComponentModel;
using System.Windows;
using MultiDnstt.App.ViewModels;
using MultiDnstt.Core.Configuration;

namespace MultiDnstt.App.Views;

public partial class JoinProfilesDialog
{
    private sealed class SourceRow(string name) : ObservableObject
    {
        private int _cloneCount;

        public string Name { get; } = name;

        public int CloneCount
        {
            get => _cloneCount;
            set => SetProperty(ref _cloneCount, value);
        }
    }

    private readonly IConfigurationService _configuration;
    private readonly SourceRow[] _sources;

    public JoinProfilesDialog(IConfigurationService configuration, IEnumerable<ProfileSummary> profiles)
    {
        _configuration = configuration;
        _sources = profiles.Select(profile => new SourceRow(profile.Name)).ToArray();
        InitializeComponent();
        SourceRows.ItemsSource = _sources;
        foreach (var source in _sources)
        {
            source.PropertyChanged += (_, _) => UpdateSummary();
        }
        NameInput.TextChanged += (_, _) => UpdateSummary();
        Loaded += (_, _) =>
        {
            NameInput.Focus();
            NameInput.SelectAll();
        };
        UpdateSummary();
    }

    public IReadOnlyList<int> CloneCounts { get; } = Enumerable.Range(0, CloneLimits.Maximum + 1).ToArray();

    public Profile? JoinedProfile { get; private set; }

    private void UpdateSummary()
    {
        var included = _sources.Where(source => source.CloneCount > 0).ToArray();
        var total = included.Sum(source => (long)source.CloneCount);
        TotalText.Text = $"Total clones: {total} (maximum {CloneLimits.Maximum})";
        SharedSettingsText.Text = included.Length == 0 ? string.Empty
            : $"Shared settings, including ports and routing, come from '{included[0].Name}'.";
        JoinButton.IsEnabled = included.Length >= 2 && total <= CloneLimits.Maximum && !string.IsNullOrWhiteSpace(NameInput.Text);
        ErrorText.Text = string.Empty;
    }

    private async void JoinClick(object sender, RoutedEventArgs e)
    {
        var name = NameInput.Text;
        var sources = _sources.Where(source => source.CloneCount > 0)
            .Select(source => new ProfileJoinSource(source.Name, source.CloneCount)).ToArray();
        Form.IsEnabled = false;
        ErrorText.Text = string.Empty;
        try
        {
            JoinedProfile = await Task.Run(() => _configuration.JoinProfiles(name, sources));
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
        finally
        {
            Form.IsEnabled = true;
        }

        if (JoinedProfile is not null)
        {
            DialogResult = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!Form.IsEnabled)
        {
            e.Cancel = true;
        }
    }
}
