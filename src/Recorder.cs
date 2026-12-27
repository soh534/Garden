namespace Garden
{
    // What is recorded with the mouse: on the capture window, which is the
    // engine's own and has no other way to say where it was clicked.
    public abstract class Recorder
    {
        protected readonly MouseEventReporter _mouseReporter;
        protected bool _isRecording = false;

        protected Recorder()
        {
            _mouseReporter = new MouseEventReporter();
            _mouseReporter.MouseClickCallback += OnMouseClick;
            _mouseReporter.MouseMoveCallback += OnMouseMove;
        }

        public virtual void StartRecording()
        {
            if (!_isRecording)
            {
                _mouseReporter.StartReporting();
                _isRecording = true;
            }
        }

        public virtual void StopRecording()
        {
            if (_isRecording)
            {
                _mouseReporter.StopReporting();
                _isRecording = false;
            }
        }

        protected abstract void OnMouseClick(object? sender, MouseEventReporter.MouseEvent e);
        protected abstract void OnMouseMove(object? sender, MouseEventReporter.MouseEvent e);

        public virtual void Dispose()
        {
            StopRecording();
            _mouseReporter.Dispose();
        }
    }
}
