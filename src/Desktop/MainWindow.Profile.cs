using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private string profileUsername = "";
    private string? protectedProfileBirthDate;
    private DateOnly? profileBirthDate;
    private bool editingBirthDate;
    private bool invalidBirthDate;
    private string ProfilePhotoPath => Path.Combine(DataDirectory, "profile-photo.png");
    private static DateOnly ProfileToday => DateOnly.FromDateTime(DateTime.Today);

    internal static string ProfileAgeRange(DateOnly birthDate, DateOnly today) =>
        birthDate.AddYears(18) <= today ? "18 and over" : "Under 18";

    private string? WithProfileContext(string? prompt)
    {
        if (!string.IsNullOrWhiteSpace(profileUsername) && ModelNickname.ValidationError(profileUsername) is null)
        {
            var nickname = JsonEncodedText.Encode(profileUsername, NicknameEncoder);
            var guidance = $"The user's preferred nickname is \"{nickname}\". Use it naturally when addressing the user.";
            prompt = string.IsNullOrWhiteSpace(prompt) ? guidance : $"{prompt}\n\n{guidance}";
        }

        return WithChatPersonalization(WithBirthdaySuggestion(prompt, ProfileToday),
            includeProjectMemory ? EffectiveProject()?.Id : null);
    }

    private void LoadLocalProfile(Preferences options)
    {
        profileUsername = options.ProfileUsername ?? "";
        protectedProfileBirthDate = options.ProtectedProfileBirthDate;
        if (protectedProfileBirthDate is null)
            return;
        try
        {
            var clear = ProtectedData.Unprotect(Convert.FromBase64String(protectedProfileBirthDate), null, DataProtectionScope.CurrentUser);
            try
            {
                if (DateOnly.TryParseExact(Encoding.UTF8.GetString(clear), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) && date <= ProfileToday)
                    profileBirthDate = date;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            profileBirthDate = null;
        }
    }

    private void OpenLocalProfile()
    {
        ProfileNameInput.Text = profileName;
        ProfileUsernameInput.Text = profileUsername;
        ProfileBirthDatePicker.Language = XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag);
        ProfileBirthDatePicker.DisplayDateEnd = DateTime.Today;
        ShowBirthDate(editable: protectedProfileBirthDate is null);
        ProfileStatus.Text = "";
    }

    private void ShowBirthDate(bool editable)
    {
        editingBirthDate = false;
        ProfileBirthDatePicker.IsDropDownOpen = false;
        ProfileBirthDatePicker.SelectedDate = null;
        ProfileBirthDatePicker.Text = "";
        ProfileBirthDatePicker.DisplayDate = DateTime.Today.AddYears(-18);
        ProfileBirthDatePicker.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        SavedBirthDateRow.Visibility = editable ? Visibility.Collapsed : Visibility.Visible;
        ProfileBirthDateLabel.Target = editable ? ProfileBirthDatePicker : ProfileBirthDateMask;
        invalidBirthDate = false;
        editingBirthDate = editable;
        UpdateProfileAge(profileBirthDate);
    }

    private void ChangeBirthDate_Click(object sender, RoutedEventArgs e)
    {
        ShowBirthDate(editable: true);
        ProfileBirthDatePicker.Focus();
        ProfileBirthDatePicker.IsDropDownOpen = true;
    }

    private void ProfileBirthDate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!editingBirthDate)
            return;
        invalidBirthDate = false;
        UpdateProfileAge(ProfileBirthDatePicker.SelectedDate is { } picked ? DateOnly.FromDateTime(picked) : profileBirthDate);
    }

    private void ProfileBirthDate_Invalid(object sender, DatePickerDateValidationErrorEventArgs e)
    {
        e.ThrowException = false;
        if (editingBirthDate)
        {
            invalidBirthDate = true;
            ProfileStatus.Text = "Choose a valid birth date on or before today.";
        }
    }

    private void UpdateProfileAge(DateOnly? birthDate) =>
        ProfileAgeStatus.Text = birthDate is { } date ? ProfileAgeRange(date, ProfileToday) : "Not set";

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        var username = ProfileUsernameInput.Text.Trim();
        if (ModelNickname.ValidationError(username) is { } usernameError)
        {
            ProfileStatus.Text = usernameError;
            ProfileUsernameInput.Focus();
            return;
        }

        var next = profileBirthDate;
        var encoded = protectedProfileBirthDate;
        var input = ProfileBirthDatePicker.Text.Trim();
        if (editingBirthDate && (invalidBirthDate || input.Length > 0))
        {
            if (invalidBirthDate ||
                !DateOnly.TryParse(input, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date) ||
                date > ProfileToday)
            {
                ProfileStatus.Text = "Choose a valid birth date on or before today.";
                return;
            }

            var clear = Encoding.UTF8.GetBytes(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            try
            {
                encoded = Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
                next = date;
            }
            catch (CryptographicException)
            {
                ProfileStatus.Text = "Windows couldn't protect the birth date. Your profile wasn't saved.";
                return;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }

        var previous = (profileName, profileUsername, protectedProfileBirthDate, profileBirthDate);
        profileName = ProfileNameInput.Text.Trim();
        profileUsername = username;
        protectedProfileBirthDate = encoded;
        profileBirthDate = next;
        if (!SavePreferences())
        {
            (profileName, profileUsername, protectedProfileBirthDate, profileBirthDate) = previous;
            ProfileStatus.Text = "Your profile couldn't be saved. Try again.";
            return;
        }

        OpenLocalProfile();
        ProfileStatus.Text = "Profile saved.";
    }

    private void ChangeProfilePhoto_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Choose a profile photo",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true)
            return;

        try
        {
            SaveProfilePhoto(picker.FileName);
            ProfileStatus.Text = "Profile photo updated.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            ProfileStatus.Text = "Couldn't use that photo. Choose a PNG, JPEG, or BMP under 20 MB.";
        }
    }

    internal void SaveProfilePhoto(string source)
    {
        using var input = File.OpenRead(source);
        if (input.Length > 20 * 1024 * 1024)
            throw new IOException("The profile photo is too large.");
        var header = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        if ((long)header.PixelWidth * header.PixelHeight > 80_000_000)
            throw new IOException("The profile photo dimensions are too large.");
        input.Position = 0;

        var decoded = new BitmapImage();
        decoded.BeginInit();
        decoded.CacheOption = BitmapCacheOption.OnLoad;
        if (header.PixelWidth >= header.PixelHeight)
            decoded.DecodePixelWidth = Math.Min(384, header.PixelWidth);
        else
            decoded.DecodePixelHeight = Math.Min(384, header.PixelHeight);
        decoded.StreamSource = input;
        decoded.EndInit();
        var side = Math.Min(decoded.PixelWidth, decoded.PixelHeight);
        var square = new CroppedBitmap(decoded, new Int32Rect(
            (decoded.PixelWidth - side) / 2, (decoded.PixelHeight - side) / 2, side, side));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(square));

        var staging = ProfilePhotoPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(staging))
                encoder.Save(output);
            File.Move(staging, ProfilePhotoPath, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
        RefreshProfilePhoto();
    }

    private void ResetProfilePhoto_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            File.Delete(ProfilePhotoPath);
            RefreshProfilePhoto();
            ProfileStatus.Text = "Default profile photo restored.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ProfileStatus.Text = "Couldn't restore the default profile photo.";
        }
    }

    private void RefreshProfilePhoto()
    {
        ImageBrush? brush = null;
        try
        {
            if (File.Exists(ProfilePhotoPath))
            {
                using var input = File.OpenRead(ProfilePhotoPath);
                var image = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            // A missing or unreadable local copy falls back to the built-in photo.
        }

        ProfileDisplayPhoto.Fill = ProfileRailPhoto.Fill = brush;
        ProfileDisplayPhoto.Visibility = ProfileRailPhoto.Visibility = ResetProfilePhotoButton.Visibility =
            brush is null ? Visibility.Collapsed : Visibility.Visible;
        ProfileDefaultPhoto.Visibility = ProfileRailDefault.Visibility =
            brush is null ? Visibility.Visible : Visibility.Collapsed;
    }
}
