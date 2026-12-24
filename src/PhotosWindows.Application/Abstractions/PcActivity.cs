namespace PhotosWindows.Application.Abstractions;

/// <summary>Whether somebody is using the PC, so that background work can use all of it when nobody is.</summary>
public interface IPcActivity
{
    /// <summary>
    /// Nobody has touched the keyboard or the mouse for a few seconds, it is not on battery and nothing fills the screen
    /// (a film, a game, a presentation). Cheap: asked before every photo.
    /// </summary>
    bool IsFree { get; }
}
