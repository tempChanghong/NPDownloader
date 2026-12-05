using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NPDownloader.App
{
    public partial class ProductFeatureHeader : UserControl
    {
        public static readonly DependencyProperty ProductNameProperty = Register(nameof(ProductName), "");
        public static readonly DependencyProperty RoleTextProperty = Register(nameof(RoleText), "");
        public static readonly DependencyProperty DescriptionProperty = Register(nameof(Description), "");
        public static readonly DependencyProperty IconProperty = Register<ImageSource?>(nameof(Icon), null);
        public static readonly DependencyProperty SurfaceBrushProperty = Register<Brush>(nameof(SurfaceBrush), Brushes.Transparent);
        public static readonly DependencyProperty FacetBrushProperty = Register<Brush>(nameof(FacetBrush), Brushes.Transparent);
        public static readonly DependencyProperty LightBrushProperty = Register<Brush>(nameof(LightBrush), Brushes.White);
        public static readonly DependencyProperty IconSurfaceBrushProperty = Register<Brush>(nameof(IconSurfaceBrush),
            new SolidColorBrush(Color.FromArgb(206, 242, 248, 246)));

        public string ProductName { get => (string)GetValue(ProductNameProperty); set => SetValue(ProductNameProperty, value); }
        public string RoleText { get => (string)GetValue(RoleTextProperty); set => SetValue(RoleTextProperty, value); }
        public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
        public ImageSource? Icon { get => (ImageSource?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
        public Brush SurfaceBrush { get => (Brush)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
        public Brush FacetBrush { get => (Brush)GetValue(FacetBrushProperty); set => SetValue(FacetBrushProperty, value); }
        public Brush LightBrush { get => (Brush)GetValue(LightBrushProperty); set => SetValue(LightBrushProperty, value); }

        public Brush IconSurfaceBrush { get => (Brush)GetValue(IconSurfaceBrushProperty); set => SetValue(IconSurfaceBrushProperty, value); }

        public ProductFeatureHeader() => InitializeComponent();

        private static DependencyProperty Register<T>(string name, T defaultValue) =>
            DependencyProperty.Register(name, typeof(T), typeof(ProductFeatureHeader), new PropertyMetadata(defaultValue));
    }
}
