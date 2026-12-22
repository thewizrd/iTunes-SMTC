namespace iTunes.SMTC
{
    public class ControllerInitializedEventArgs : EventArgs
    {
        public string Key { get; internal set; }
    }

    public class ControllerDestroyedEventArgs : EventArgs
    {
        public string Key { get; internal set; }
    }
}
