using System;
using System.Windows.Input;

namespace PhoneBridge.Desktop.ViewModels
{
    public sealed class RelayCommand : ICommand
    {
        private readonly Action<object> _execute;
        private readonly Predicate<object> _canExecute;

        public event EventHandler CanExecuteChanged;

        public static RelayCommand ForParameter(Action<object> execute, Predicate<object> canExecute)
        {
            return new RelayCommand(execute, canExecute);
        }

        private RelayCommand(Action<object> execute, Predicate<object> canExecute)
        {
            if (execute == null)
            {
                throw new ArgumentNullException("execute");
            }
            _execute = execute;
            _canExecute = canExecute;
        }

        public RelayCommand(Action execute)
            : this(delegate(object _) { execute(); }, null)
        {
        }

        public RelayCommand(Action execute, Func<bool> canExecute)
            : this(delegate(object _) { execute(); }, delegate(object _) { return canExecute(); })
        {
        }

        public bool CanExecute(object parameter)
        {
            return _canExecute == null || _canExecute(parameter);
        }

        public void Execute(object parameter)
        {
            _execute(parameter);
        }

        public void RaiseCanExecuteChanged()
        {
            EventHandler handler = CanExecuteChanged;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }
    }
}
