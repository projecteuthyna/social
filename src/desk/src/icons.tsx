// The design system's icons, Phosphor: the regular weight, and the filled one for "on".
import arrowLeft from '../../../design-system/icons/regular/arrow-left.svg';
import arrowSquareOut from '../../../design-system/icons/regular/arrow-square-out.svg';
import caretDown from '../../../design-system/icons/regular/caret-down.svg';
import chatCircle from '../../../design-system/icons/regular/chat-circle.svg';
import heart from '../../../design-system/icons/regular/heart.svg';
import heartFill from '../../../design-system/icons/fill/heart-fill.svg';
import image from '../../../design-system/icons/regular/image.svg';
import pencil from '../../../design-system/icons/regular/pencil-simple.svg';
import plus from '../../../design-system/icons/regular/plus.svg';
import quotes from '../../../design-system/icons/regular/quotes.svg';
import repeat from '../../../design-system/icons/regular/repeat.svg';
import thumbsDown from '../../../design-system/icons/regular/thumbs-down.svg';
import thumbsDownFill from '../../../design-system/icons/fill/thumbs-down-fill.svg';
import thumbsUp from '../../../design-system/icons/regular/thumbs-up.svg';
import thumbsUpFill from '../../../design-system/icons/fill/thumbs-up-fill.svg';
import userPlus from '../../../design-system/icons/regular/user-plus.svg';
import warning from '../../../design-system/icons/regular/warning.svg';
import x from '../../../design-system/icons/regular/x.svg';

const all = {
  arrowLeft, arrowSquareOut, caretDown, chatCircle, heart, heartFill, image, pencil, plus, quotes, repeat,
  thumbsDown, thumbsDownFill, thumbsUp, thumbsUpFill, userPlus, warning, x,
};

export type IconName = keyof typeof all;

/** An icon beside words that say the same: it is hidden from a screen reader. */
export function Icon({ name, size = 20 }: { name: IconName; size?: number }) {
  return (
    <span
      class="icon" aria-hidden="true" style={{ width: `${size}px`, height: `${size}px` }}
      dangerouslySetInnerHTML={{ __html: all[name] }}
    />
  );
}
