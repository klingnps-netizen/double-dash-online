using System;
using System.Collections.Generic;
using System.Text;

namespace Ddo.Ui
{
    /// <summary>
    /// The twelve boxes of "Join a room" as pure logic. Typing is forgiving (lower case, O for 0,
    /// I and L for 1, U for V; anything that is not a code character is ignored). Completed is
    /// raised each time an edit leaves twelve characters in the boxes - that is the auto-join.
    /// </summary>
    public sealed class CodeEntryModel
    {
        public const int Length = RoomCode.Length;

        private readonly StringBuilder chars = new StringBuilder(Length);
        private int cursor;

        /// <summary>Raised after every change of the text or the cursor.</summary>
        public event Action Changed;
        /// <summary>Raised when an edit makes the code complete. The argument is the 12 characters, no dashes.</summary>
        public event Action<string> Completed;

        public string Text { get { return chars.ToString(); } }
        public int Count { get { return chars.Length; } }
        /// <summary>0..Count: the box the next character goes into.</summary>
        public int Cursor { get { return cursor; } }
        public bool IsComplete { get { return chars.Length == Length; } }
        /// <summary>"ABCD-EFGH-JKMN", or the part typed so far.</summary>
        public string Formatted { get { return RoomCode.Format(chars.ToString()); } }

        /// <summary>True if the character was a code character and went in.</summary>
        public bool Type(char c)
        {
            bool accepted = Put(c);
            if (accepted) AfterEdit();
            return accepted;
        }

        /// <summary>Types several characters; ones that are not code characters are skipped. Returns how many went in.</summary>
        public int Type(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int accepted = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (Put(text[i])) accepted++;
            }
            if (accepted > 0) AfterEdit();
            return accepted;
        }

        /// <summary>Removes the character before the cursor.</summary>
        public bool Backspace()
        {
            if (cursor <= 0) return false;
            chars.Remove(cursor - 1, 1);
            cursor--;
            RaiseChanged();
            return true;
        }

        /// <summary>Removes the character at the cursor.</summary>
        public bool Delete()
        {
            if (cursor >= chars.Length) return false;
            chars.Remove(cursor, 1);
            RaiseChanged();
            return true;
        }

        public void Clear()
        {
            if (chars.Length == 0 && cursor == 0) return;
            chars.Length = 0;
            cursor = 0;
            RaiseChanged();
        }

        public void MoveLeft()
        {
            SetCursor(cursor - 1);
        }

        public void MoveRight()
        {
            SetCursor(cursor + 1);
        }

        public void Home()
        {
            SetCursor(0);
        }

        public void End()
        {
            SetCursor(chars.Length);
        }

        /// <summary>Clicking a box: the cursor goes there (or to the first empty box if that one is further right).</summary>
        public void SetCursor(int index)
        {
            if (index < 0) index = 0;
            if (index > chars.Length) index = chars.Length;
            if (index == cursor) return;
            cursor = index;
            RaiseChanged();
        }

        /// <summary>Replaces everything (a paste). Characters that are not code characters are dropped; at most twelve are kept.</summary>
        public void SetText(string text)
        {
            string clean = RoomCode.Normalize(text);
            if (clean.Length > Length) clean = clean.Substring(0, Length);
            chars.Length = 0;
            chars.Append(clean);
            cursor = chars.Length;
            AfterEdit();
        }

        private bool Put(char c)
        {
            int value = Base32.ValueOf(c);
            if (value < 0) return false;
            char normal = Base32.Alphabet[value];
            if (chars.Length < Length)
            {
                chars.Insert(cursor, normal);
                cursor++;
                return true;
            }
            // Full: typing over a box that the cursor was put on corrects that box.
            if (cursor >= Length) return false;
            chars[cursor] = normal;
            cursor++;
            return true;
        }

        private void AfterEdit()
        {
            RaiseChanged();
            if (chars.Length == Length)
            {
                Action<string> handler = Completed;
                if (handler != null) handler(chars.ToString());
            }
        }

        private void RaiseChanged()
        {
            Action handler = Changed;
            if (handler != null) handler();
        }
    }

    public enum PasteKind
    {
        /// <summary>Nothing usable on the clipboard.</summary>
        Nothing = 0,
        /// <summary>Twelve code characters. Text = the 12 characters.</summary>
        Code = 1,
        /// <summary>Fewer than twelve code characters. Text = what there was.</summary>
        PartialCode = 2,
        /// <summary>A long invite that reads correctly. Text = the invite, cleaned.</summary>
        Invite = 3,
        /// <summary>It starts like an invite but is damaged.</summary>
        BadInvite = 4,
        /// <summary>A lot of text with no room code in it.</summary>
        NoCodeFound = 5
    }

    public sealed class PasteResult
    {
        public PasteKind Kind;
        public string Text = "";
    }

    /// <summary>
    /// Makes sense of whatever the player pasted: a code with or without dashes, a code inside a
    /// chat message ("the code is xfgv-9z91-kbxx see you"), or a long invite, possibly broken over
    /// two lines or followed by other words.
    /// </summary>
    public static class PasteCleaner
    {
        private const int MaxPaste = 4096;
        private static readonly char[] Spaces = new char[] { ' ', '\t', '\r', '\n', '\u00A0' };

        public static PasteResult Clean(string pasted)
        {
            PasteResult result = new PasteResult();
            if (pasted == null) return result;
            string text = pasted.Length > MaxPaste ? pasted.Substring(0, MaxPaste) : pasted;
            if (text.Trim().Length == 0) return result;

            int inviteAt = FindInvitePrefix(text);
            if (inviteAt >= 0)
            {
                string invite = ReadInvite(text.Substring(inviteAt));
                if (invite != null)
                {
                    result.Kind = PasteKind.Invite;
                    result.Text = invite;
                }
                else
                {
                    result.Kind = PasteKind.BadInvite;
                }
                return result;
            }

            string whole = RoomCode.Normalize(text);
            if (whole.Length == 0) return result;
            if (whole.Length == RoomCode.Length)
            {
                result.Kind = PasteKind.Code;
                result.Text = whole;
                return result;
            }
            if (whole.Length < RoomCode.Length)
            {
                result.Kind = PasteKind.PartialCode;
                result.Text = whole;
                return result;
            }

            string found = FindCodeInWords(text);
            if (found != null)
            {
                result.Kind = PasteKind.Code;
                result.Text = found;
                return result;
            }
            result.Kind = PasteKind.NoCodeFound;
            return result;
        }

        private static int FindInvitePrefix(string text)
        {
            int a = text.IndexOf("DDO1:", StringComparison.OrdinalIgnoreCase);
            int b = text.IndexOf("DD01:", StringComparison.OrdinalIgnoreCase);
            if (a < 0) return b;
            if (b < 0) return a;
            return Math.Min(a, b);
        }

        /// <summary>fromPrefix starts at "DDO1:". Returns the invite without spaces, or null if no reading of it is valid.</summary>
        private static string ReadInvite(string fromPrefix)
        {
            string[] words = fromPrefix.Split(Spaces, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder joined = new StringBuilder();
            for (int i = 0; i < words.Length && i < 12; i++)
            {
                joined.Append(words[i]);
                JoinTarget target;
                if (Invite.TryDecode(joined.ToString(), out target)) return joined.ToString();
            }
            return null;
        }

        /// <summary>Looks for twelve code characters with correct check bits: in one word, in up to three words in a row, or inside a longer word.</summary>
        private static string FindCodeInWords(string text)
        {
            string[] words = text.Split(Spaces, StringSplitOptions.RemoveEmptyEntries);
            List<string> clean = new List<string>(words.Length);
            for (int i = 0; i < words.Length; i++) clean.Add(RoomCode.Normalize(words[i]));

            for (int start = 0; start < clean.Count; start++)
            {
                string run = "";
                for (int n = 0; n < 3 && start + n < clean.Count; n++)
                {
                    run += clean[start + n];
                    if (run.Length > RoomCode.Length) break;
                    if (run.Length == RoomCode.Length && IsValidCode(run)) return run;
                }
            }
            for (int i = 0; i < clean.Count; i++)
            {
                string word = clean[i];
                for (int at = 0; at + RoomCode.Length <= word.Length; at++)
                {
                    string window = word.Substring(at, RoomCode.Length);
                    if (IsValidCode(window)) return window;
                }
            }
            return null;
        }

        private static bool IsValidCode(string twelve)
        {
            JoinTarget target;
            return RoomCode.TryDecode(twelve, out target);
        }
    }
}
