package android.view;

/*
 * Renzo Shiori's own MotionEvent, written against the public Android API
 * (names and constant values as documented at developer.android.com). The
 * android-jar stub this used to come from was re-published without it.
 *
 * shortcut: one pointer, no history, no per-axis store beyond scroll; enough for
 * KcefWebViewProvider and extensions that obtain() a tap. Grow it if an
 * extension needs multi-touch.
 */
public final class MotionEvent extends InputEvent {
    public static final int ACTION_MASK = 0xff;
    public static final int ACTION_DOWN = 0;
    public static final int ACTION_UP = 1;
    public static final int ACTION_MOVE = 2;
    public static final int ACTION_CANCEL = 3;
    public static final int ACTION_OUTSIDE = 4;
    public static final int ACTION_POINTER_DOWN = 5;
    public static final int ACTION_POINTER_UP = 6;
    public static final int ACTION_HOVER_MOVE = 7;
    public static final int ACTION_SCROLL = 8;
    public static final int ACTION_HOVER_ENTER = 9;
    public static final int ACTION_HOVER_EXIT = 10;
    public static final int ACTION_POINTER_INDEX_MASK = 0xff00;
    public static final int ACTION_POINTER_INDEX_SHIFT = 8;

    public static final int AXIS_X = 0;
    public static final int AXIS_Y = 1;
    public static final int AXIS_VSCROLL = 9;
    public static final int AXIS_HSCROLL = 10;

    public static final int BUTTON_PRIMARY = 1;
    public static final int BUTTON_SECONDARY = 2;
    public static final int BUTTON_TERTIARY = 4;

    private long downTime;
    private long eventTime;
    private int action;
    private float x;
    private float y;
    private int metaState;
    private int buttonState;
    private float vScroll;
    private float hScroll;
    private int source;

    private MotionEvent() {
    }

    public static MotionEvent obtain(long downTime, long eventTime, int action, float x, float y, int metaState) {
        MotionEvent e = new MotionEvent();
        e.downTime = downTime;
        e.eventTime = eventTime;
        e.action = action;
        e.x = x;
        e.y = y;
        e.metaState = metaState;
        return e;
    }

    public static MotionEvent obtain(MotionEvent other) {
        MotionEvent e = obtain(other.downTime, other.eventTime, other.action, other.x, other.y, other.metaState);
        e.buttonState = other.buttonState;
        e.vScroll = other.vScroll;
        e.hScroll = other.hScroll;
        e.source = other.source;
        return e;
    }

    public void recycle() {
    }

    public long getDownTime() { return downTime; }
    public long getEventTime() { return eventTime; }
    public int getAction() { return action; }
    public int getActionMasked() { return action & ACTION_MASK; }
    public int getActionIndex() { return (action & ACTION_POINTER_INDEX_MASK) >> ACTION_POINTER_INDEX_SHIFT; }
    public void setAction(int action) { this.action = action; }
    public int getMetaState() { return metaState; }
    public int getButtonState() { return buttonState; }
    public void setButtonState(int buttonState) { this.buttonState = buttonState; }
    public int getPointerCount() { return 1; }
    public int getPointerId(int pointerIndex) { return 0; }
    public float getX() { return x; }
    public float getY() { return y; }
    public float getX(int pointerIndex) { return x; }
    public float getY(int pointerIndex) { return y; }
    public float getRawX() { return x; }
    public float getRawY() { return y; }
    public void setLocation(float x, float y) { this.x = x; this.y = y; }
    public void offsetLocation(float dx, float dy) { x += dx; y += dy; }

    public float getAxisValue(int axis) {
        switch (axis) {
            case AXIS_X: return x;
            case AXIS_Y: return y;
            case AXIS_VSCROLL: return vScroll;
            case AXIS_HSCROLL: return hScroll;
            default: return 0f;
        }
    }

    public float getAxisValue(int axis, int pointerIndex) { return getAxisValue(axis); }

    /** Not in Android's API: lets the host build a scroll event, which obtain() can't express. */
    public void setScroll(float vertical, float horizontal) { vScroll = vertical; hScroll = horizontal; }

    @Override public int getDeviceId() { return 0; }
    @Override public int getSource() { return source; }
    public void setSource(int source) { this.source = source; }
    @Override public void writeToParcel(android.os.Parcel dest, int flags) { }
}
