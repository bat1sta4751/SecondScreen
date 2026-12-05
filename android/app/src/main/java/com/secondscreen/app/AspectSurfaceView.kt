package com.secondscreen.app

import android.content.Context
import android.util.AttributeSet
import android.view.SurfaceView
import kotlin.math.roundToInt

class AspectSurfaceView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : SurfaceView(context, attrs, defStyleAttr) {

    private var videoWidth = 1920
    private var videoHeight = 1080
    private var scaleMode = "fit" // "fit", "fill", "stretch"

    fun setVideoFormat(width: Int, height: Int, mode: String) {
        if (width > 0 && height > 0) {
            videoWidth = width
            videoHeight = height
        }
        scaleMode = mode
        requestLayout()
    }

    fun setScaleMode(mode: String) {
        scaleMode = mode
        requestLayout()
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val availW = MeasureSpec.getSize(widthMeasureSpec)
        val availH = MeasureSpec.getSize(heightMeasureSpec)

        if (availW <= 0 || availH <= 0 || videoWidth <= 0 || videoHeight <= 0 || scaleMode == "stretch") {
            setMeasuredDimension(availW, availH)
            return
        }

        val videoAspect = videoWidth.toFloat() / videoHeight.toFloat()
        val viewAspect = availW.toFloat() / availH.toFloat()

        val measuredW: Int
        val measuredH: Int

        if (scaleMode == "fill") {
            if (videoAspect > viewAspect) {
                measuredH = availH
                measuredW = (availH * videoAspect).roundToInt()
            } else {
                measuredW = availW
                measuredH = (availW / videoAspect).roundToInt()
            }
        } else {
            // fit (letterbox/pillarbox keeping exact aspect ratio)
            if (videoAspect > viewAspect) {
                measuredW = availW
                measuredH = (availW / videoAspect).roundToInt()
            } else {
                measuredH = availH
                measuredW = (availH * videoAspect).roundToInt()
            }
        }

        setMeasuredDimension(measuredW, measuredH)
    }
}
