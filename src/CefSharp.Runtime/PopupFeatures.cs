using System;

namespace CefSharp.Core
{
    /// <summary>Snapshot of the window features requested by a popup.</summary>
    public class PopupFeatures : IPopupFeatures, IDisposable
    {
        internal PopupFeatures(int? x, int? y, int? width, int? height, bool isPopup)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            IsPopup = isPopup;
        }

        /// <inheritdoc/>
        public virtual int? X { get; }

        /// <inheritdoc/>
        public virtual int? Y { get; }

        /// <inheritdoc/>
        public virtual int? Width { get; }

        /// <inheritdoc/>
        public virtual int? Height { get; }

        /// <inheritdoc/>
        public virtual bool IsPopup { get; }

        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~PopupFeatures() => Dispose(false);

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>The snapshot owns no native storage.</summary>
        protected virtual void Dispose(bool disposing) { }
    }
}
