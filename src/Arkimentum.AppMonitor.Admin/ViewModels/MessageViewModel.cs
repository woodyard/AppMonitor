using System.Windows.Input;
using Arkimentum.AppMonitor.Admin.Resources;
using Arkimentum.AppMonitor.UI;

namespace Arkimentum.AppMonitor.Admin.ViewModels;

/// <summary>How a message reads: which glyph and which accent the brand-styled message window uses.</summary>
public enum DialogTone
{
    Info,
    Success,
    Warning,
    Critical,
}

/// <summary>How a question with an alternative was answered. Closing the window any other way is <see cref="Cancel"/>.</summary>
public enum DialogChoice
{
    Cancel,
    Accept,
    Alternative,
}

/// <summary>The brand-styled replacement for MessageBox: a title, a body, and one to three buttons.</summary>
public sealed class MessageViewModel : DialogViewModel
{
    public MessageViewModel(string title, string message, DialogTone tone, string acceptText, string? cancelText,
        string? alternativeText = null)
    {
        Title = title;
        Message = message;
        Tone = tone;
        AcceptText = acceptText;
        CancelText = cancelText;
        AlternativeText = alternativeText;
        AcceptCommand = new RelayCommand(() => Answer(DialogChoice.Accept));
        AlternativeCommand = new RelayCommand(() => Answer(DialogChoice.Alternative));
        CancelCommand = new RelayCommand(() => Close(false));
    }

    private void Answer(DialogChoice choice)
    {
        Choice = choice;
        Close(true);
    }

    /// <summary>What was pressed; stays <see cref="DialogChoice.Cancel"/> for Esc, the X and the cancel button.</summary>
    public DialogChoice Choice { get; private set; } = DialogChoice.Cancel;

    public string Title { get; }

    public string Message { get; }

    public DialogTone Tone { get; }

    public string AcceptText { get; }

    public string? CancelText { get; }

    public bool HasCancel => !string.IsNullOrEmpty(CancelText);

    /// <summary>The second way forward between cancel and accept; most messages have none.</summary>
    public string? AlternativeText { get; }

    public bool HasAlternative => !string.IsNullOrEmpty(AlternativeText);

    public string Glyph => Tone switch
    {
        DialogTone.Success => Strings.GlyphSuccess,
        DialogTone.Warning => Strings.GlyphWarning,
        DialogTone.Critical => Strings.GlyphError,
        _ => Strings.GlyphAbout,
    };

    public bool IsCritical => Tone == DialogTone.Critical;

    public bool IsWarning => Tone == DialogTone.Warning;

    public ICommand AcceptCommand { get; }

    public ICommand AlternativeCommand { get; }

    public ICommand CancelCommand { get; }
}
