//! Smooth-edged rounded bars on a plain block of pixels. GDI draws them with steps.

/// 0xRRGGBB, which is also how a 32-bit bitmap keeps it.
pub type Colour = u32;

pub struct Canvas<'a> {
    pub pixels: &'a mut [u32],
    pub width: usize,
}

impl Canvas<'_> {
    /// Positions are pixels; fractions of one are drawn as such, so slow movement is even.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub fn bar(&mut self, left: f32, top: f32, width: f32, height: f32, radius: f32, colour: Colour) {
        self.shape(left, top, width, height, radius, |_| (colour, 1.0));
    }

    /// The same, with a colour and a strength for every place along it, from nought to one.
    #[allow(clippy::too_many_arguments)]
    pub fn shape(&mut self, left: f32, top: f32, width: f32, height: f32, radius: f32, colour: impl Fn(f32) -> (Colour, f32)) {
        if width <= 0.0 || height <= 0.0 || self.width == 0 {
            return;
        }

        let radius = radius.min(width / 2.0).min(height / 2.0);
        let (centre_x, centre_y) = (left + width / 2.0, top + height / 2.0);
        let rows = self.pixels.len() / self.width;
        let range = |from: f32, to: f32, most: usize| (from.floor().max(0.0) as usize)..(to.ceil().max(0.0) as usize).min(most);
        for y in range(top, top + height, rows) {
            for x in range(left, left + width, self.width) {
                // How far the middle of this pixel is outside the outline.
                let dx = (x as f32 + 0.5 - centre_x).abs() - (width / 2.0 - radius);
                let dy = (y as f32 + 0.5 - centre_y).abs() - (height / 2.0 - radius);
                let outside = dx.max(0.0).hypot(dy.max(0.0)) + dx.max(dy).min(0.0) - radius;
                let cover = (0.5 - outside).clamp(0.0, 1.0);
                if cover > 0.0 {
                    let pixel = &mut self.pixels[y * self.width + x];
                    let (colour, strength) = colour(((x as f32 + 0.5 - left) / width).clamp(0.0, 1.0));
                    *pixel = mix(*pixel, colour, cover * strength);
                }
            }
        }
    }
}

pub fn mix(under: Colour, over: Colour, amount: f32) -> Colour {
    let channel = |shift: u32| {
        let (a, b) = ((under >> shift & 0xFF) as f32, (over >> shift & 0xFF) as f32);
        ((a + (b - a) * amount).round() as u32) << shift
    };
    channel(16) | channel(8) | channel(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn draw(left: f32, width: f32) -> Vec<u32> {
        let mut pixels = vec![0; 20 * 10];
        Canvas { pixels: &mut pixels, width: 20 }.bar(left, 2.0, width, 6.0, 3.0, 0xFFFFFF);
        pixels
    }

    #[test]
    fn a_bar_is_solid_inside_soft_at_the_corner_and_nowhere_else() {
        let pixels = draw(2.0, 16.0);
        assert_eq!(pixels[5 * 20 + 10], 0xFFFFFF);
        assert_eq!(pixels[20 + 10], 0);
        let corner = pixels[2 * 20 + 3];
        assert!(corner > 0 && corner < 0xFFFFFF, "{corner:x}");
    }

    #[test]
    fn a_bar_that_leaves_the_picture_is_cut_and_an_empty_one_is_not_drawn() {
        draw(-30.0, 100.0);
        draw(15.0, 100.0);
        assert!(draw(25.0, 5.0).iter().all(|p| *p == 0));
        assert!(draw(2.0, 0.0).iter().all(|p| *p == 0));
    }

    #[test]
    fn a_shape_takes_its_colour_from_the_place_along_it() {
        let mut pixels = vec![0; 20];
        Canvas { pixels: &mut pixels, width: 20 }.shape(0.0, 0.0, 20.0, 1.0, 0.0, |at| (if at < 0.5 { 0xFF0000 } else { 0x0000FF }, 1.0));
        assert_eq!((pixels[2], pixels[17]), (0xFF0000, 0x0000FF));
        Canvas { pixels: &mut pixels, width: 20 }.shape(0.0, 0.0, 20.0, 1.0, 0.0, |_| (0xFFFFFF, 0.0));
        assert_eq!(pixels[2], 0xFF0000);
    }

    #[test]
    fn colours_mix_by_channel() {
        assert_eq!(mix(0x000000, 0xFF8040, 0.5), 0x804020);
        assert_eq!(mix(0x123456, 0xFFFFFF, 0.0), 0x123456);
    }
}
