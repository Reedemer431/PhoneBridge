using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PhoneBridge.Interop
{
    internal sealed class PairTransaction
    {
        public string SessionId { get; set; }
        public string TxId { get; set; }
        public string BindingId { get; set; }
        public string AndroidPin { get; set; }
        public string PcPin { get; set; }
        public string PriorBindingId { get; set; }
        public string State { get; set; }
        public long PreparedAt { get; set; }
        public bool Confirmed { get; set; }

        internal bool Matches(PairFrame message, string pin)
        {
            return message.Id("sessionId") == SessionId && message.Id("bindingId") == BindingId &&
                message.Id("txId") == TxId && pin == AndroidPin;
        }

        internal PairTransaction With(string state, bool confirmed = false)
        {
            var updated = (PairTransaction)MemberwiseClone();
            updated.State = state;
            updated.Confirmed = confirmed;
            return updated;
        }
    }

    internal sealed class PairSlots
    {
        public string ActiveId { get; set; }
        public List<PairTransaction> Decisions { get; set; } = new List<PairTransaction>();

        internal PairTransaction Active => Decisions.Find(item => item.BindingId == ActiveId);
        internal PairTransaction Prepared => Decisions.Find(item => item.State == "PREPARED");
    }

    // The pairing service serializes calls. Memory is switched only after the file replacement succeeds.
    internal sealed class PairBindingStore
    {
        private readonly string _file;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        internal PairSlots Slots { get; private set; }

        internal PairBindingStore(string file)
        {
            _file = file;
            Slots = File.Exists(file) ? _json.Deserialize<PairSlots>(File.ReadAllText(file, Encoding.UTF8)) : new PairSlots();
            if (Slots == null || Slots.Decisions == null || (Slots.ActiveId != null && Slots.Active?.State != "COMMITTED"))
                throw new InvalidDataException("Invalid binding journal.");
        }

        internal void Save(PairTransaction transaction, string bindingId)
        {
            var changed = new PairSlots { ActiveId = bindingId, Decisions = new List<PairTransaction>(Slots.Decisions) };
            if (transaction != null)
            {
                int index = changed.Decisions.FindIndex(item => item.TxId == transaction.TxId);
                if (index < 0) changed.Decisions.Add(transaction);
                else changed.Decisions[index] = transaction;
            }
            if (bindingId != Slots.ActiveId)
                changed.Decisions.RemoveAll(item => item.State == "COMMITTED" && item.BindingId != bindingId);
            var data = new UTF8Encoding(false, true).GetBytes(_json.Serialize(changed));
            Directory.CreateDirectory(Path.GetDirectoryName(_file));
            var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(_file)) File.Replace(temporary, _file, null);
                else File.Move(temporary, _file);
                Slots = changed;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}
