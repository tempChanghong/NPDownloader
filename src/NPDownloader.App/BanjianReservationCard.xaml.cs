using System.Windows;
using System.Windows.Controls;

namespace NPDownloader.App
{
    public partial class BanjianReservationCard : UserControl
    {
        public BanjianReservationCard() => InitializeComponent();

        internal void ApplyProductEmphasis(bool featured)
        {
            BanjianFeaturedSurface.Visibility = featured ? Visibility.Visible : Visibility.Collapsed;
            BanjianSurface.Visibility = featured ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
